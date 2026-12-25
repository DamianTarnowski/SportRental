using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using SportRental.Admin.Services.Dashboard;
using SportRental.Admin.Services.Guards;
using SportRental.Admin.Services.Reports;
using SportRental.Admin.Services.Search;
using SportRental.Admin.Services.Time;
using SportRental.Admin.Tests.Integration.Infrastructure;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;

namespace SportRental.Admin.Tests.Integration;

[Collection("postgres")]
[Trait("Category", "KombajnIntegration")]
public sealed class PaymentRegisterPostgresTests(PostgresFixture pg)
{
    private static readonly DateTime Now = new(2027, 1, 1, 11, 0, 0, DateTimeKind.Utc);
    private readonly Guid _shop = Guid.NewGuid();
    private readonly Guid _customer = Guid.NewGuid();

    [Fact]
    public async Task DashboardWindows_ShowOnlyTheirShareOfSplitReceiptsAcrossNewYear()
    {
        var midnight = PolishTimeZone.ToUtc(new DateTime(2027, 1, 1));
        var split = Booking(100m, "Paid");
        split.DepositAmount = 30m;
        split.DepositPaidAtUtc = midnight.AddTicks(-10);
        split.PaidAtUtc = midnight;
        var both = Booking(100m, "Paid");
        both.DepositAmount = 20m;
        both.DepositPaidAtUtc = midnight;
        both.PaidAtUtc = Now;
        var partial = Booking(20m, "Paid");
        partial.PaidAtUtc = midnight.AddHours(-2);
        partial.StartDateUtc = Now.AddHours(-1);
        var refunded = Booking(100m, "Refunded");
        refunded.PaidAtUtc = Now;
        var cancelled = Booking(100m, "Paid");
        cancelled.Status = RentalStatus.Cancelled;
        cancelled.PaidAtUtc = Now;
        await SeedAsync([split, both, partial, refunded, cancelled]);

        await using var db = pg.CreateDbContext();
        db.RequireTenant(_shop);
        var dashboard = await new DashboardMetricsService(new Factory(pg)).GetAtAsync(_shop, Now);
        dashboard.UnpaidRentals.Should().Be(2);
        dashboard.PaidTodayAmount.Should().Be(170m);
        dashboard.DueTodayAmount.Should().Be(180m);
        dashboard.OverdueAmount.Should().Be(80m);
        dashboard.MonthRevenueAmount.Should().Be(170m);
        dashboard.TodayRevenue.Should().Be(400m);

        async Task<PaymentRegisterPage> Open(string view, decimal expected)
        {
            var result = await PaymentRegister.ReadAsync(db, new PaymentSelection.All(), PaymentWindow.Parse(view), null, 1, Now);
            result.WindowAmount.Should().Be(expected);
            result.Entries.Sum(r => r.Contribution).Should().Be(expected);
            return result;
        }

        var paid = await Open("paid-today", dashboard.PaidTodayAmount);
        paid.Overview.ReceiptsToday.Should().Be(3);
        paid.Entries.Single(e => e.Rental.Id == split.Id).Contribution.Should().Be(70m);
        paid.Entries.Single(e => e.Rental.Id == both.Id).Contribution.Should().Be(100m);
        (await Open("due-today", dashboard.DueTodayAmount)).Entries.Should().HaveCount(2);
        (await Open("overdue", dashboard.OverdueAmount)).Entries.Should().ContainSingle()
            .Which.Rental.Id.Should().Be(partial.Id);
        await Open("month", dashboard.MonthRevenueAmount);
        await Open("plan", dashboard.TodayRevenue);
    }

    [Fact]
    public async Task PostgresAndRuntime_AgreeOnLegacyCreditPartialPaymentAndRefundStatuses()
    {
        List<(Rental Rental, decimal Expected)> cases =
        [
            (Booking(0, "Paid"), 100),
            (Booking(0, " succeeded "), 100),
            (Booking(0, "DepositPaid"), 0),
            (Booking(0, ""), 0),
            (Booking(25, "Paid"), 25),
            (Booking(300, "paid"), 100),
            (Booking(40, "PartiallyPaid"), 40),
            (Booking(75, "Refunded"), 0),
            (Booking(100, "refunded"), 0),
            (Booking(100, "DepositRefunded"), 0),
            (Booking(100, "depositrefunded"), 100),
            (Booking(110, "DepositRefunded"), 100)
        ];
        cases[^2].Rental.ReturnDepositRefund = 10m;
        cases[^1].Rental.PaidAtUtc = Now;
        await SeedAsync(cases.Select(c => c.Rental));

        await using var db = pg.CreateDbContext();
        db.RequireTenant(_shop);
        var projected = await db.Rentals.AsNoTracking().Select(RentalCredit.Projection)
            .Select(c => new { c.Booking.Id, c.Amount }).ToDictionaryAsync(c => c.Id, c => c.Amount);
        foreach (var (rental, expected) in cases)
        {
            RentalGuards.GetPaidAmount(rental).Should().Be(expected);
            projected[rental.Id].Should().Be(expected);
        }

        var paid = await PaymentRegister.ReadAsync(db, new PaymentSelection.Paid(), null, null, 1, Now);
        paid.Entries.Select(e => e.Rental.Id).Should().BeEquivalentTo(
            cases.Where(c => c.Expected >= c.Rental.TotalAmount).Select(c => c.Rental.Id));
        var pending = await PaymentRegister.ReadAsync(db, new PaymentSelection.Pending(), null, null, 1, Now);
        pending.Counts.Pending.Should().Be(pending.Total);
        pending.Total.Should().Be(cases.Count - paid.Total);
    }

    [Fact]
    public async Task PaymentSearch_MatchesOldInvoicesAndKsefReferencesBeforePagingAndScopesCounts()
    {
        var old = Booking(100m, "Paid");
        old.Id = new Guid("fdcc34fd-b0b1-42eb-8e08-f43a43f9c167");
        old.CreatedAtUtc = Now.AddYears(-1);
        var invoice = new Invoice
        {
            Id = Guid.NewGuid(), TenantId = _shop, CustomerId = _customer, RentalId = old.Id,
            Number = "FV/01/2026/0012", KsefNumber = "FA-REF-TEST-21", GrossAmount = 100m, NetAmount = 100m
        };
        var recent = Enumerable.Range(1, 501).Select(i =>
        {
            var booking = Booking(0m, "");
            booking.Id = new Guid(i, 0, 0, new byte[8]);
            return booking;
        });
        await SeedAsync([old, .. recent], invoice);

        await using var db = pg.CreateDbContext();
        db.RequireTenant(_shop);
        var all = await PaymentRegister.ReadAsync(db, new PaymentSelection.All(), null, null, 1, Now);
        all.Counts.All.Should().Be(502);
        all.Counts.Pending.Should().Be(501);
        all.Counts.Paid.Should().Be(1);
        all.Entries.Should().HaveCount(PaymentRegisterPage.Size).And.NotContain(r => r.Rental.Id == old.Id);
        foreach (var term in new[] { "fv/01/2026/0012", "ref-test-21", "#FDCC34FD", "UM/2026/FDCC34" })
        {
            var result = await PaymentRegister.ReadAsync(db, new PaymentSelection.All(), null, term, 99, Now);
            result.Entries.Should().ContainSingle().Which.Rental.Id.Should().Be(old.Id);
            result.Number.Should().Be(1);
            result.Counts.Should().Be(new PaymentCounts(All: 1, Paid: 1));
        }
    }

    private Rental Booking(decimal paid, string status) => new()
    {
        Id = Guid.NewGuid(), TenantId = _shop, CustomerId = _customer, Status = RentalStatus.Pending,
        StartDateUtc = Now.AddHours(2), EndDateUtc = Now.AddDays(1), CreatedAtUtc = Now,
        TotalAmount = 100m, PaidAmount = paid, PaymentStatus = status
    };

    private async Task SeedAsync(IEnumerable<Rental> bookings, Invoice? invoice = null)
    {
        await pg.ResetDataAsync();
        await using var db = pg.CreateDbContext();
        db.EnableSystemCrossTenantAccess();
        db.Tenants.Add(new Tenant { Id = _shop, Name = "Sklep" });
        db.Customers.Add(new Customer { Id = _customer, TenantId = _shop, FullName = "Jan Testowy" });
        db.Rentals.AddRange(bookings);
        if (invoice is not null)
            db.Invoices.Add(invoice);
        await db.SaveChangesAsync();
    }

    private sealed class Factory(PostgresFixture fixture) : IDbContextFactory<ApplicationDbContext>
    {
        public ApplicationDbContext CreateDbContext() => fixture.CreateDbContext();
        public Task<ApplicationDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(CreateDbContext());
    }
}
