using System.Data.Common;
using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using SportRental.Admin.Services.Contracts;
using SportRental.Admin.Services.Guards;
using SportRental.Admin.Services.Rentals;
using SportRental.Admin.Tests.Integration.Infrastructure;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;
using SportRental.Shared.Models;

namespace SportRental.Admin.Tests.Integration;

[Collection("postgres")]
[Trait("Category", "KombajnIntegration")]
public sealed class CustomerRentalHistoryPostgresTests(PostgresFixture pg)
{
    private static readonly DateTime Now = new(2027, 2, 1, 7, 0, 0, DateTimeKind.Utc);
    private readonly Guid _customer = Guid.NewGuid();
    private readonly Guid _shop = Guid.NewGuid();
    private readonly Guid _otherShop = Guid.NewGuid();
    private readonly ContractAccessLinkService _contracts = new(new EphemeralDataProtectionProvider());

    [Fact]
    public async Task OrderOnTheBoundary_StaysTogetherWithItsOriginalSequenceAcrossStatusFilters()
    {
        var order = Order();
        var first = Booking(_shop, 0, RentalStatus.Completed);
        var second = Booking(_otherShop, 10, RentalStatus.Confirmed);
        first.MarketplaceOrder = second.MarketplaceOrder = order;
        first.OrderSequence = 1;
        second.OrderSequence = 2;
        var ordinary = Enumerable.Range(1, 12).Where(i => i != 10)
            .Select(i => Booking(_shop, i, RentalStatus.Confirmed)).ToList();
        var cancelled = Booking(_shop, 14, RentalStatus.Cancelled);
        await SeedAsync([.. ordinary, first, second, cancelled]);
        var commands = new Reads();
        await using var db = Reader(commands);
        var history = new CustomerRentalHistory(db, _customer, _contracts, Now);

        var page = await history.PageAsync(new(), default);
        page.Page.Should().Be(1);
        page.Orders.Should().Be(13);
        page.Pages.Should().Be(2);
        page.Counts.Should().Be(new RentalHistoryCounts(12, 1, 1));
        page.Items.Select(i => i.Id).Should().Equal(ordinary.Take(9).Select(r => r.Id).Append(first.Id).Append(second.Id));
        page.Items.TakeLast(2).Should().OnlyContain(i => i.OrderRentalCount == 2 && i.MarketplaceOrderNumber == order.OrderNumber);
        commands.Sql.Should().HaveCount(3);
        commands.Sql[1].Should().ContainEquivalentOf("array_agg");
        commands.Sql.Last().Should().NotContain("RegulationsTextSnapshot");
        db.ChangeTracker.Entries().Should().BeEmpty();

        var following = await history.PageAsync(new() { Page = int.MaxValue }, default);
        following.Page.Should().Be(2);
        following.Items.Select(i => i.Id).Should().Equal(ordinary[9].Id, ordinary[10].Id, cancelled.Id);
        page.Items.Select(i => i.Id).Intersect(following.Items.Select(i => i.Id)).Should().BeEmpty();

        var open = await history.PageAsync(new() { Status = "Active", Search = "#rs-test" }, default);
        open.Counts.Should().Be(new RentalHistoryCounts(1, 1, 0));
        var visible = open.Items.Should().ContainSingle().Subject;
        visible.Id.Should().Be(second.Id);
        visible.OrderSequence.Should().Be(2);
        visible.OrderRentalCount.Should().Be(2);
        commands.Sql.Last().Should().NotContainEquivalentOf("ILIKE");
        var previous = commands.Sql.Count;
        var empty = await history.PageAsync(new() { Status = "cancelled", Search = order.OrderNumber }, default);
        commands.Sql.Count.Should().Be(previous + 1);
        empty.Counts.All.Should().Be(2);
        empty.Orders.Should().Be(0);
        empty.Items.Should().BeEmpty();
    }

    [Fact]
    public async Task SearchRunsBeforePagingAndTreatsPickupCodesAndWildcardsAsTyped()
    {
        var skis = Booking(_otherShop, 30, RentalStatus.Confirmed);
        skis.Id = Guid.Parse("BADCE123-0000-4000-8000-000000000001");
        skis.Items.Add(new RentalItem
        {
            Id = Guid.NewGuid(), Quantity = 2, PricePerDay = 60m, Subtotal = 120m,
            Product = new Product { Id = Guid.NewGuid(), TenantId = _otherShop, Name = "Narty 100%_Pro", Sku = "N-2" }
        });
        var rows = Enumerable.Range(1, 21).Select(day => Booking(_shop, day, RentalStatus.Confirmed));
        await SeedAsync([.. rows, skis]);
        await using var db = pg.CreateDbContext().EnableSystemCrossTenantAccess();
        var history = new CustomerRentalHistory(db, _customer, _contracts, Now);
        foreach (var term in new[] { "narty", "%_", "#BADCE123", "Zakopane", "Górska", "szlak" })
        {
            var results = await history.PageAsync(new() { Search = term, Page = 4 }, default);
            results.Page.Should().Be(1);
            results.Counts.All.Should().Be(1);
            var view = results.Items.Should().ContainSingle().Subject;
            view.Id.Should().Be(skis.Id);
            view.Title.Should().Be("Narty 100%_Pro");
            view.PickupCity.Should().Be("Zakopane");
            view.Items.Single().Quantity.Should().Be(2);
            view.Items.Single().CanBookAgain.Should().BeTrue();
            view.Quantity.Should().Be(2);
        }
    }

    [Fact]
    public async Task DetailsAndReceipt_FetchOnlySelectedBookingsAndReturnAnEmptyResultForAnEmptySelection()
    {
        var order = Order();
        var bike = Booking(_shop, 1, RentalStatus.Confirmed);
        bike.ContractUrl = "contracts/example.pdf";
        var kayak = Booking(_otherShop, 2, RentalStatus.Pending);
        bike.MarketplaceOrder = kayak.MarketplaceOrder = order;
        bike.OrderSequence = 1;
        kayak.OrderSequence = 2;
        await SeedAsync([bike, kayak, .. Enumerable.Range(3, 31).Select(day => Booking(_otherShop, day, RentalStatus.Completed))]);
        var reads = new Reads();
        await using var db = Reader(reads);
        var history = new CustomerRentalHistory(db, _customer, _contracts, Now);
        var single = await history.ReadAsync(null, null, null, null, [bike.Id], default);
        single.Should().ContainSingle().Which.Id.Should().Be(bike.Id);
        single[0].PublicContractUrl.Should().StartWith("/c/");
        single[0].OrderRentalCount.Should().Be(2);
        reads.Sql.Should().ContainSingle();
        reads.Sql.Single().Should().NotContain("RegulationsTextSnapshot");

        var group = await history.ReadAsync(null, null, null, order.Id, null, default);
        group.Select(r => r.Id).Should().Equal(bike.Id, kayak.Id);
        (await history.ReadAsync(null, null, null, null, [], default)).Should().BeEmpty();
        var list = await history.ReadAsync("confirmed", Now, Now.AddDays(7), null, null, default);
        list.Should().ContainSingle().Which.Id.Should().Be(bike.Id);
        reads.Sql.Should().HaveCount(4);
    }

    [Fact]
    public async Task AmountDueAndOnlineCancellation_AgreeWithTheCounterForPartialPaymentsReturnsAndEarlyIssue()
    {
        var partial = Booking(_shop, 1, RentalStatus.Confirmed);
        partial.PaymentStatus = "Paid";
        partial.PaidAmount = 20m;
        var issued = Booking(_shop, 2, RentalStatus.Confirmed);
        issued.IssuedAtUtc = Now;
        var returned = Booking(_shop, 3, RentalStatus.Completed);
        returned.PaidAmount = returned.TotalAmount;
        returned.DepositAmount = 70m;
        returned.DepositPaidAtUtc = Now.AddDays(-1);
        returned.DamageCharge = 80m;
        returned.ReturnDepositRefund = 40m;
        var cashDeposit = Booking(_shop, 4, RentalStatus.Confirmed);
        cashDeposit.DepositAmount = 30m;
        cashDeposit.DepositPaidAtUtc = Now;
        cashDeposit.PaymentIntentId = "  ";
        var cancelled = Booking(_shop, 5, RentalStatus.Cancelled);
        var unpaid = Booking(_shop, 6, RentalStatus.Pending);
        Rental[] rentals = [partial, issued, returned, cashDeposit, cancelled, unpaid];
        await SeedAsync(rentals);
        await using var db = pg.CreateDbContext().EnableSystemCrossTenantAccess();
        var history = new CustomerRentalHistory(db, _customer, _contracts, Now);
        var rows = (await history.PageAsync(new(), default)).Items;
        rows.Should().HaveCount(6);
        rows.Where(r => r.CanCancel).Should().ContainSingle().Which.Id.Should().Be(unpaid.Id);
        rows.Single(r => r.Id == cancelled.Id).AmountDue.Should().Be(0m);
        rows.Single(r => r.Id == returned.Id).AmountDue.Should().Be(50m);
        rows.Single(r => r.Id == partial.Id).CreditedAmount.Should().Be(20m);
        foreach (var rental in rentals.Where(r => r.Id != cancelled.Id))
            rows.Single(r => r.Id == rental.Id).AmountDue.Should().Be(RentalGuards.GetOutstandingAmount(rental));
    }

    [Fact]
    public async Task PaidDamageAmountsAreSeparateFromTheRentalPriceInHistoryAndDetails()
    {
        var booking = Booking(_shop, -2, RentalStatus.Completed);
        booking.PaymentStatus = "Paid";
        booking.PaidAmount = booking.TotalAmount;
        booking.DepositAmount = 100m;
        booking.DepositPaidAtUtc = Now.AddDays(-2);
        booking.ReturnDepositRefund = 40m;
        booking.DamageCharge = 80m;
        booking.DepositAppliedToDamage = 60m;
        booking.DamagePayment = new DamageReceipt { Id = Guid.NewGuid(), Amount = 20m, Method = "Cash", PaidAtUtc = Now };
        await SeedAsync([booking]);
        await using var db = pg.CreateDbContext().EnableSystemCrossTenantAccess();
        var history = new CustomerRentalHistory(db, _customer, _contracts, Now);
        var page = await history.PageAsync(new(), default);
        var details = await history.ReadAsync(null, null, null, null, [booking.Id], default);
        foreach (var row in new[] { page.Items.Single(), details.Single() })
        {
            row.DamagePaidAmount.Should().Be(20m);
            row.DamagePaidAtUtc.Should().Be(Now);
            row.DepositAppliedToDamage.Should().Be(60m);
            row.DamageCharge.Should().Be(80m);
            row.AmountDue.Should().Be(0m);
            row.CreditedAmount.Should().Be(booking.TotalAmount);
        }
    }

    private Rental Booking(Guid tenantId, int day, RentalStatus status) => new()
    {
        Id = Guid.NewGuid(), TenantId = tenantId, CustomerId = _customer, TotalAmount = 120m,
        StartDateUtc = Now.AddDays(day), EndDateUtc = Now.AddDays(day).AddHours(5), Status = status
    };

    private MarketplaceOrder Order() => new()
    {
        Id = Guid.NewGuid(), CustomerId = _customer, OrderNumber = "RS-TEST-2027", IdempotencyKey = "order-2027",
        CreatedAtUtc = Now, UpdatedAtUtc = Now, TotalAmount = 240m,
        CheckoutSession = new CheckoutSession
        {
            Id = Guid.NewGuid(), IdempotencyKey = "order-2027", PayloadJson = "{}",
            CreatedAtUtc = Now, ExpiresAtUtc = Now.AddHours(1), IsProcessed = true
        }
    };

    private async Task SeedAsync(Rental[] bookings)
    {
        await pg.ResetDataAsync();
        await using var db = pg.CreateDbContext().EnableSystemCrossTenantAccess();
        db.Tenants.AddRange(new Tenant { Id = _shop, Name = "Przystań" }, new Tenant { Id = _otherShop, Name = "Szlak" });
        db.CompanyInfos.Add(new CompanyInfo
        {
            Id = Guid.NewGuid(), TenantId = _otherShop, Name = "Szlak", City = "Zakopane", Address = "Górska 8"
        });
        db.Customers.Add(new Customer { Id = _customer, TenantId = _shop, FullName = "Joanna Testowa" });
        db.Rentals.AddRange(bookings);
        await db.SaveChangesAsync();
    }

    private ApplicationDbContext Reader(Reads interceptor) => new ApplicationDbContext(
        new DbContextOptionsBuilder<ApplicationDbContext>().UseNpgsql(pg.ConnectionString)
            .AddInterceptors(interceptor).Options).EnableSystemCrossTenantAccess();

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
