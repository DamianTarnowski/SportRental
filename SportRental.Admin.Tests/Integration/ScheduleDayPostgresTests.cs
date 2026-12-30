using System.Data.Common;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using SportRental.Admin.Services.Rentals;
using SportRental.Admin.Services.Time;
using SportRental.Admin.Tests.Integration.Infrastructure;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;

namespace SportRental.Admin.Tests.Integration;

[Collection("postgres")]
[Trait("Category", "KombajnIntegration")]
public sealed class ScheduleDayPostgresTests(PostgresFixture pg)
{
    private readonly Guid _shop = Guid.NewGuid();
    private readonly Guid _other = Guid.NewGuid();
    private readonly Guid _customer = Guid.NewGuid();

    [Fact]
    public async Task MonthlyCellAndDayDialogAgreeOnOvernightRentalsAndMidnightReturnsAcrossBothClockChanges()
    {
        foreach (var (day, length) in new[] { (new DateTime(2027, 3, 28), 23), (new DateTime(2027, 10, 31), 25) })
        {
            var start = PolishTimeZone.ToUtc(day);
            var end = PolishTimeZone.ToUtc(day.AddDays(1));
            (end - start).TotalHours.Should().Be(length);
            var carried = Rent(start.AddDays(-2), end.AddDays(2));
            var midnight = Rent(start.AddDays(-1), start);
            var exact = Rent(start, end);
            var late = Rent(end.AddMinutes(-60), end.AddMinutes(-10));
            var tomorrow = Rent(end, end.AddHours(2));
            var cancelled = Rent(start, end);
            cancelled.Status = RentalStatus.Cancelled;
            var foreign = Rent(start.AddHours(1), end.AddHours(-1));
            foreign.TenantId = _other;
            await SeedAsync(carried, midnight, exact, late, tomorrow, cancelled, foreign);

            var reads = new Reads();
            await using var db = Reader(reads);
            var result = await ScheduleDay.ReadAsync(db, _shop, day);
            result.Bookings.Select(b => b.Id).Should().Equal(carried.Id, midnight.Id, exact.Id, late.Id);
            result.Pickups.Select(b => b.Id).Should().Equal(exact.Id, late.Id);
            result.Returns.Select(b => b.Id).Should().Equal(midnight.Id, late.Id);
            result.Contracts.Should().BeEmpty();
            reads.Sql.Should().ContainSingle();
        }
    }

    [Fact]
    public async Task DayUsesOneProjectionAndShowsOutstandingAmountsInsteadOfFullPrices()
    {
        var day = new DateTime(2027, 1, 21);
        var start = PolishTimeZone.ToUtc(day);
        var partial = Rent(start.AddHours(8), start.AddHours(12));
        partial.PaymentStatus = "PartiallyPaid";
        partial.PaidAmount = 65m;
        partial.Items.Add(new RentalItem
        {
            Id = Guid.NewGuid(), Quantity = 2,
            Product = new Product { Id = Guid.NewGuid(), TenantId = _shop, Name = "Narty", Sku = "N-123" }
        });
        var free = Rent(start.AddHours(9), start.AddHours(13));
        free.TotalAmount = 0m;
        var futureContract = Rent(start.AddDays(2), start.AddDays(3));
        futureContract.CreatedAtUtc = start.AddMinutes(25);
        futureContract.ContractUrl = "contract.pdf";
        var paid = Rent(start.AddHours(10), start.AddHours(14));
        paid.PaymentStatus = "Paid";
        await SeedAsync(partial, futureContract, free, paid);

        var reads = new Reads();
        await using var db = Reader(reads);
        var result = await ScheduleDay.ReadAsync(db, _shop, day);
        result.Bookings.Should().HaveCount(3);
        result.Pickups.Should().HaveCount(3);
        result.Returns.Should().HaveCount(3);
        result.Contracts.Should().ContainSingle().Which.Id.Should().Be(futureContract.Id);
        var bill = result.Payments.Should().ContainSingle().Subject;
        bill.Id.Should().Be(partial.Id);
        bill.Customer.Should().Be("Joanna Testowa");
        bill.FirstProduct.Should().Be("Narty");
        bill.Quantity.Should().Be(2);
        bill.Price.Should().Be(100m);
        bill.Due.Should().Be(35m);
        reads.Sql.Should().ContainSingle().Which.Should().NotContain("PaymentIntentId").And.NotContain("DocumentNumber")
            .And.NotContain("ReturnNotes").And.NotContain("RegulationsSnapshot");
    }

    private Rental Rent(DateTime start, DateTime end) => new()
    {
        Id = Guid.NewGuid(), TenantId = _shop, CustomerId = _customer, TotalAmount = 100m,
        StartDateUtc = start, EndDateUtc = end, Status = RentalStatus.Confirmed, CreatedAtUtc = start.AddDays(-1)
    };

    private async Task SeedAsync(params Rental[] bookings)
    {
        await pg.ResetDataAsync();
        await using var db = pg.CreateDbContext().EnableSystemCrossTenantAccess();
        db.Tenants.AddRange(new Tenant { Id = _shop, Name = "Góry" }, new Tenant { Id = _other, Name = "Morze" });
        db.Customers.Add(new Customer { Id = _customer, TenantId = _shop, FullName = "Joanna Testowa" });
        db.Rentals.AddRange(bookings);
        await db.SaveChangesAsync();
    }

    private ApplicationDbContext Reader(Reads interceptor) => new(
        new DbContextOptionsBuilder<ApplicationDbContext>().UseNpgsql(pg.ConnectionString)
            .AddInterceptors(interceptor).Options);

    private sealed class Reads : DbCommandInterceptor
    {
        internal List<string> Sql { get; } = [];

        public override ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command, CommandExecutedEventData eventData, DbDataReader result,
            CancellationToken cancellationToken = default)
        {
            Sql.Add(command.CommandText);
            return ValueTask.FromResult(result);
        }
    }
}
