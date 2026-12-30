using System.Data.Common;
using System.Text;
using System.Xml.Linq;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using SportRental.Admin.Services;
using SportRental.Admin.Services.Invoices;
using SportRental.Admin.Services.Storage;
using SportRental.Admin.Services.Time;
using SportRental.Admin.Tests.Integration.Infrastructure;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;

namespace SportRental.Admin.Tests.Integration;

[Collection("postgres")]
[Trait("Category", "KombajnIntegration")]
public sealed class InvoiceHistoryPostgresTests(PostgresFixture pg)
{
    private readonly Guid _shop = Guid.NewGuid();
    private readonly Guid _customer = Guid.NewGuid();
    private readonly Guid _product = Guid.NewGuid();
    private readonly DeskClock _clock = new(new DateTime(2026, 12, 31, 23, 1, 0, DateTimeKind.Utc));

    [Fact]
    public async Task ReprintingAfterExtensionAndProductRenameKeepsTheOriginalServiceAndPayment()
    {
        var booking = Booking();
        await SeedAsync(booking);
        var factory = new Factory(pg);
        var writer = Service(factory);
        var exporter = new KsefInvoiceExportService(factory, _clock);
        var original = await writer.CreateForRentalAsync(booking.Id, _shop);
        original.Number.Should().Be("FV/2027/0001");
        original.IssuedAtUtc.Should().Be(_clock.GetUtcNow().UtcDateTime);
        original.RentalSnapshot!.Items.Should().ContainSingle().Which.Name.Should().Be("Narty 165");
        var description = InvoiceService.BuildLineItemDescription(original);
        description.Should().Contain("Narty 165 (2 szt.)").And.Contain("28.12.2026–30.12.2026");
        var (xml, _, _) = await exporter.GenerateKsefFa3XmlAsync(original.Id, _shop);
        var (csv, _, count) = await exporter.ExportInvoicesCsvAsync(_shop, new DateOnly(2027, 1, 1), DateOnly.MaxValue);
        count.Should().Be(1);
        Encoding.UTF8.GetString(csv).Should().Contain(";BLIK;");
        var document = XDocument.Parse(Encoding.UTF8.GetString(xml).TrimStart('\uFEFF'));
        XNamespace ns = KsefInvoiceExportService.KsefFa3Namespace;
        document.Descendants(ns + "P_1").Single().Value.Should().Be("2027-01-01");
        document.Descendants(ns + "P_6").Single().Value.Should().Be("2026-12-30");
        document.Descendants(ns + "P_7").Single().Value.Should().Contain("Narty 165");
        document.Descendants(ns + "DataZaplaty").Single().Value.Should().Be("2026-12-28");

        await using (var edit = pg.CreateDbContext().RequireTenant(_shop))
        {
            var rental = await edit.Rentals.Include(r => r.Items).SingleAsync();
            rental.EndDateUtc = rental.EndDateUtc.AddDays(4);
            rental.TotalAmount = 350m;
            rental.PaymentMethod = "Cash";
            rental.PaidAtUtc = rental.StartDateUtc.AddDays(2);
            rental.Items.Single().Subtotal = 350m;
            rental.Items.Single().Quantity = 3;
            (await edit.Products.SingleAsync()).Name = "Narty 175 po zmianie";
            (await edit.Customers.SingleAsync()).FullName = "Nowe dane w profilu";
            (await edit.CompanyInfos.SingleAsync()).Name = "Zmieniony sprzedawca";
            await edit.SaveChangesAsync();
        }

        var repeated = await writer.CreateForRentalAsync(booking.Id, _shop);
        repeated.Id.Should().Be(original.Id);
        repeated.GrossAmount.Should().Be(246m);
        var loaded = (await writer.GetByIdAsync(original.Id, _shop))!;
        loaded.Rental!.Items.Single().Product!.Name.Should().Contain("po zmianie");
        InvoiceService.BuildLineItemDescription(loaded).Should().Be(description);
        var pdf = await writer.GeneratePdfAsync(original.Id, _shop);
        Encoding.ASCII.GetString(pdf, 0, 5).Should().Be("%PDF-");
        (await exporter.GenerateKsefFa3XmlAsync(original.Id, _shop)).XmlBytes.Should().Equal(xml);
        (await exporter.ExportInvoicesCsvAsync(_shop, new DateOnly(2027, 1, 1), DateOnly.MaxValue)).CsvBytes.Should().Equal(csv);
        (await exporter.ExportInvoicesCsvAsync(_shop, null, new DateOnly(2026, 12, 31))).RowCount.Should().Be(0);
    }

    [Fact]
    public async Task SparseLegacyLedgerAndMissingOrStaleCounterResumeAfterTheLargestNumericSerial()
    {
        var bookings = Enumerable.Range(0, 7).Select(_ => Booking()).ToArray();
        await SeedAsync(bookings);
        await using var db = pg.CreateDbContext().RequireTenant(_shop);
        string[] legacy = ["FV/2027/0001", "FV/2027/0003", "FV/2027/0008", "FV/2027/8888/KOR", "FV/2027/01/0900"];
        for (var i = 0; i < legacy.Length; i++)
        {
            db.Invoices.Add(new Invoice
            {
                Id = Guid.NewGuid(), TenantId = _shop, CustomerId = _customer, RentalId = bookings[i].Id,
                Number = legacy[i], Status = i == 2 ? InvoiceStatus.Cancelled : InvoiceStatus.Issued
            });
        }
        await db.SaveChangesAsync();
        var writer = Service(new Factory(pg));
        var first = await writer.CreateForRentalAsync(bookings[5].Id, _shop);
        first.Number.Should().Be("FV/2027/0009");
        await db.InvoiceCounters.Where(c => c.TenantId == _shop && c.Year == 2027)
            .ExecuteUpdateAsync(set => set.SetProperty(c => c.NextNumber, 3L));
        var second = await writer.CreateForRentalAsync(bookings[6].Id, _shop);
        second.Number.Should().Be("FV/2027/0010");
        (await db.InvoiceCounters.AsNoTracking().SingleAsync()).NextNumber.Should().Be(11L);
    }

    [Fact]
    public async Task IssuingAnInvoiceWaitsForTheRentalEditAndUsesTheWinningPrice()
    {
        var booking = Booking();
        await SeedAsync(booking);
        await using var edit = pg.CreateDbContext().RequireTenant(_shop);
        await using var transaction = await edit.Database.BeginTransactionAsync();
        await edit.Rentals.Where(r => r.Id == booking.Id).ExecuteUpdateAsync(set =>
            set.SetProperty(r => r.TotalAmount, 399m).SetProperty(r => r.PaidAmount, 399m));
        await edit.RentalItems.Where(i => i.RentalId == booking.Id)
            .ExecuteUpdateAsync(set => set.SetProperty(i => i.Subtotal, 399m));

        var probe = new RowLock();
        var call = Service(new Factory(pg, probe)).CreateForRentalAsync(booking.Id, _shop);
        await probe.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        call.IsCompleted.Should().BeFalse();
        await transaction.CommitAsync();
        var invoice = await call.WaitAsync(TimeSpan.FromSeconds(10));
        invoice.GrossAmount.Should().Be(399m);
        invoice.RentalSnapshot!.Items.Single().Subtotal.Should().Be(399m);
        invoice.Status.Should().Be(InvoiceStatus.Paid);
    }

    [Fact]
    public async Task AConcurrentCancellationPreventsIssuanceAndLeavesTheSequenceIntact()
    {
        var booking = Booking();
        var next = Booking();
        await SeedAsync(booking, next);
        await using var db = pg.CreateDbContext().RequireTenant(_shop);
        await using var transaction = await db.Database.BeginTransactionAsync();
        await db.Rentals.Where(r => r.Id == booking.Id).ExecuteUpdateAsync(set =>
            set.SetProperty(r => r.Status, RentalStatus.Cancelled));

        var probe = new RowLock();
        var writer = Service(new Factory(pg, probe));
        var call = writer.CreateForRentalAsync(booking.Id, _shop);
        await probe.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        call.IsCompleted.Should().BeFalse();
        await transaction.CommitAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await call.WaitAsync(TimeSpan.FromSeconds(10)));
        (await db.Invoices.CountAsync()).Should().Be(0);
        (await writer.CreateForRentalAsync(next.Id, _shop)).Number.Should().Be("FV/2027/0001");
    }

    [Fact]
    public async Task PaymentDeadlineKeepsTheLocalDateThroughTheSpringClockChange()
    {
        var booking = Booking();
        await SeedAsync(booking);
        _clock.Utc = new DateTime(2027, 3, 21, 22, 30, 0, DateTimeKind.Utc);
        var invoice = await Service(new Factory(pg)).CreateForRentalAsync(booking.Id, _shop);
        PolishTimeZone.FromUtc(invoice.DueAtUtc).Should().Be(new DateTime(2027, 4, 4, 23, 30, 0));
    }

    [Fact]
    public async Task ParallelFirstAllocationsFollowTheNumericSeriesBeyondFourDigits()
    {
        var bookings = Enumerable.Range(0, 7).Select(_ => Booking()).ToArray();
        await SeedAsync(bookings);
        await using var db = pg.CreateDbContext().RequireTenant(_shop);
        string[] oldNumbers = ["FV/2027/9999", "FV/2027/10000", "FV/2027/99000/EXTRA"];
        for (var i = 0; i < oldNumbers.Length; i++)
            db.Invoices.Add(new Invoice
            {
                Id = Guid.NewGuid(), TenantId = _shop, CustomerId = _customer, RentalId = bookings[i].Id,
                Number = oldNumbers[i], Status = InvoiceStatus.Issued
            });
        await db.SaveChangesAsync();

        var service = Service(new Factory(pg));
        var invoices = await Task.WhenAll(bookings.Skip(oldNumbers.Length)
            .Select(rental => service.CreateForRentalAsync(rental.Id, _shop)));
        invoices.Select(i => i.Number).Should().BeEquivalentTo(
            new[] { "FV/2027/10001", "FV/2027/10002", "FV/2027/10003", "FV/2027/10004" });
        (await db.InvoiceCounters.SingleAsync()).NextNumber.Should().Be(10005);
    }

    private InvoiceService Service(Factory factory) =>
        new(factory, Mock.Of<IFileStorage>(), NullLogger<InvoiceService>.Instance, clock: _clock);

    private Rental Booking() => new()
    {
        Id = Guid.NewGuid(), TenantId = _shop, CustomerId = _customer, TotalAmount = 246m, PaidAmount = 246m,
        PaymentStatus = "Paid", PaymentMethod = "BLIK", Status = RentalStatus.Active,
        StartDateUtc = new DateTime(2026, 12, 28, 8, 0, 0, DateTimeKind.Utc),
        EndDateUtc = new DateTime(2026, 12, 30, 15, 0, 0, DateTimeKind.Utc),
        PaidAtUtc = new DateTime(2026, 12, 28, 8, 0, 0, DateTimeKind.Utc),
        Items = [new RentalItem { Id = Guid.NewGuid(), ProductId = _product, Quantity = 2, PricePerDay = 61.5m, Subtotal = 246m }]
    };

    private async Task SeedAsync(params Rental[] bookings)
    {
        await pg.ResetDataAsync();
        await using var db = pg.CreateDbContext().EnableSystemCrossTenantAccess();
        db.Tenants.Add(new Tenant { Id = _shop, Name = "Sklep" });
        db.CompanyInfos.Add(new CompanyInfo
        {
            Id = Guid.NewGuid(), TenantId = _shop, NIP = "5261040828", Name = "Pierwszy sprzedawca",
            Address = "Ulica Testowa 4", City = "Zakopane", PostalCode = "34-500"
        });
        db.Customers.Add(new Customer { Id = _customer, TenantId = _shop, FullName = "Joanna Testowa" });
        db.Products.Add(new Product { Id = _product, TenantId = _shop, Name = "Narty 165", Sku = "N-123" });
        db.Rentals.AddRange(bookings);
        await db.SaveChangesAsync();
    }

    private sealed class DeskClock(DateTime now) : TimeProvider
    {
        internal DateTime Utc { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Utc;
    }

    private sealed class Factory(PostgresFixture fixture, RowLock? probe = null) : IDbContextFactory<ApplicationDbContext>
    {
        public ApplicationDbContext CreateDbContext() => probe is null
            ? fixture.CreateUnscopedDbContext()
            : new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseNpgsql(fixture.ConnectionString).AddInterceptors(probe).Options);
    }

    private sealed class RowLock : DbCommandInterceptor
    {
        internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("FOR UPDATE") && command.CommandText.Contains("\"Rentals\""))
                Started.TrySetResult();
            return ValueTask.FromResult(result);
        }
    }
}
