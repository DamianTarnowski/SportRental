using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using SportRental.Admin.Hubs;
using SportRental.Admin.Payments;
using SportRental.Admin.Services;
using SportRental.Admin.Services.Logging;
using SportRental.Admin.Services.Dashboard;
using SportRental.Admin.Services.Guards;
using SportRental.Admin.Services.Reports;
using SportRental.Admin.Services.Rentals;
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
        dashboard.MonthRevenue.Should().Be(170m);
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
        await Open("month", dashboard.MonthRevenue);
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

    [Fact]
    public async Task RefundableDeposit_IsNotAnAdvanceAndVoucherCreditStaysOnItsRedemptionDate()
    {
        var midnight = PolishTimeZone.ToUtc(new DateTime(2027, 1, 1));
        var booking = Booking(150m, "Paid");
        booking.TotalAmount = 150m;
        booking.DepositAmount = 300m;
        booking.DepositPaidAtUtc = midnight.AddHours(-2);
        booking.PaidAtUtc = midnight.AddHours(1);
        booking.MarketplaceOrder = new MarketplaceOrder
        {
            Id = Guid.NewGuid(), OrderNumber = "ORDER-001", CustomerId = _customer,
            DepositAmount = 300m, TotalAmount = 150m, IdempotencyKey = "order-001",
            CheckoutSession = new CheckoutSession
            {
                Id = Guid.NewGuid(), IdempotencyKey = "order-001", PayloadJson = "{}",
                CreatedAtUtc = midnight.AddHours(-2), ExpiresAtUtc = midnight.AddHours(-1), IsProcessed = true
            },
            CreatedAtUtc = midnight.AddHours(-2), UpdatedAtUtc = midnight
        };
        booking.MarketplaceOrderId = booking.MarketplaceOrder.Id;
        await SeedAsync([booking]);

        await using var db = pg.CreateDbContext();
        db.RequireTenant(_shop);
        var paid = await RentalCashFlow.ReadAsync(db, Now, new PaymentWindow.Today());
        paid.Totals.PaidToday.Should().Be(150m);
        paid.Totals.PaidThisMonth.Should().Be(150m);
        paid.Totals.ReceiptsToday.Should().Be(1);
        paid.Contributions[booking.Id].Should().Be(150m);
        RentalGuards.GetCollectedInUtcWindow(booking, midnight, midnight.AddDays(1)).Should().Be(150m);

        db.VoucherRedemptions.Add(new VoucherRedemption
        {
            Id = Guid.NewGuid(), TenantId = _shop, RentalId = booking.Id, Amount = 40m,
            RedeemedAtUtc = midnight.AddHours(-2),
            Voucher = new Voucher { Id = Guid.NewGuid(), TenantId = _shop, Code = "VCH-TEST-001", InitialBalance = 40m }
        });
        await db.SaveChangesAsync();

        var current = await RentalCashFlow.ReadAsync(db, Now, new PaymentWindow.Month());
        current.Totals.PaidToday.Should().Be(110m);
        current.Totals.PaidThisMonth.Should().Be(110m);
        current.Contributions[booking.Id].Should().Be(110m);
        var previous = await RentalCashFlow.ReadAsync(db, midnight.AddMinutes(-1), new PaymentWindow.Today());
        previous.Totals.PaidToday.Should().Be(40m);
        previous.Totals.ReceiptsToday.Should().Be(1);
        previous.Contributions[booking.Id].Should().Be(40m);
    }

    [Fact]
    public async Task PaymentFilters_SeparateFeeFromUncoveredDamageAndExcludeUnbilledDrafts()
    {
        var damage = Booking(100m, "Paid");
        damage.StartDateUtc = Now.AddHours(-1);
        damage.Status = RentalStatus.Active;
        damage.DamageCharge = 150m;
        var covered = Booking(100m, "Paid");
        covered.DepositAmount = 150m;
        covered.ReturnDepositRefund = 40m;
        covered.DamageCharge = 100m;
        covered.Status = RentalStatus.Completed;
        var returned = Booking(100m, "Paid");
        returned.Status = RentalStatus.Completed;
        returned.DamageCharge = 60m;
        returned.StartDateUtc = Now.AddDays(-3);
        var draft = Booking(0m, "");
        draft.Status = RentalStatus.Draft;
        var zero = Booking(0m, "");
        zero.Status = RentalStatus.Draft;
        zero.TotalAmount = 0m;
        await SeedAsync([damage, covered, returned, draft, zero]);

        await using var db = pg.CreateDbContext();
        db.RequireTenant(_shop);
        var register = await PaymentRegister.ReadAsync(db, new PaymentSelection.All(), null, null, 1, Now);
        register.Counts.Should().Be(new PaymentCounts(All: 3, Pending: 1, Paid: 1, Overdue: 1));
        register.Overview.Overdue.Should().Be(150m);
        register.Overview.UnpaidRentals.Should().Be(0, "the equipment fee is fully paid");
        var late = await PaymentRegister.ReadAsync(db, new PaymentSelection.Overdue(), new PaymentWindow.Overdue(), null, 1, Now);
        late.Total.Should().Be(late.Overview.OverdueCount);
        late.Entries.Should().ContainSingle().Which.Rental.Id.Should().Be(damage.Id);
        late.Entries.Single().Contribution.Should().Be(150m);
        FeeToCollect.Capture(damage).Due.Should().Be(0m);
        var pending = await PaymentRegister.ReadAsync(db, new PaymentSelection.Pending(), null, null, 1, Now);
        pending.Entries.Should().ContainSingle().Which.Rental.Id.Should().Be(returned.Id);
    }

    [Fact]
    public async Task FeeCollection_OnlyOneCashierCanSettleTheDisplayedBalanceAndAnOldPriceCannotBeAccepted()
    {
        var first = Booking(25m, "Partial");
        first.DamageCharge = 50m;
        var second = Booking(0m, "");
        await SeedAsync([first, second]);

        async Task<CounterPaymentResult> Collect(FeeToCollect fee, string method)
        {
            await using var scoped = pg.CreateDbContext();
            scoped.RequireTenant(_shop);
            return await CounterPayment.RecordAsync(scoped, fee, method, Now);
        }

        var fee = FeeToCollect.Capture(first);
        fee.Due.Should().Be(75m);
        var outcomes = await Task.WhenAll(Collect(fee, "Cash"), Collect(fee, "Card"));
        outcomes.Count(o => o is PaymentRecorded).Should().Be(1);
        outcomes.Count(o => o is PaymentNotRecorded).Should().Be(1);
        await using var db = pg.CreateDbContext();
        db.RequireTenant(_shop);
        var saved = await db.Rentals.AsNoTracking().SingleAsync(r => r.Id == first.Id);
        saved.PaidAmount.Should().Be(100m);
        saved.PaymentMethod.Should().Be(outcomes[0] is PaymentRecorded ? "Cash" : "Card");
        RentalGuards.GetOutstandingAmount(saved).Should().Be(50m);

        var stale = FeeToCollect.Capture(second);
        await db.Rentals.Where(r => r.Id == second.Id).ExecuteUpdateAsync(set => set.SetProperty(r => r.TotalAmount, 200m));
        (await Collect(stale, "Cash") is PaymentNotRecorded).Should().BeTrue();
        (await db.Rentals.AsNoTracking().SingleAsync(r => r.Id == second.Id)).PaidAmount.Should().Be(0m);
    }

    [Fact]
    public async Task RefundingTheSameCounterPaymentTwice_CannotReleaseTheDepositOrStartAnOnlineRefund()
    {
        var booking = Booking(100m, "Paid");
        booking.PaymentMethod = "Cash";
        booking.PaidAtUtc = Now;
        booking.DepositAmount = 250m;
        booking.DepositPaidAtUtc = Now.AddHours(-2);
        booking.PaymentIntentId = "deposit-for-qa";
        await SeedAsync([booking]);
        var gateway = new Mock<IPaymentGateway>(MockBehavior.Strict);
        var command = new RentalRefundPaymentCommand(_shop, booking.Id, Expected: RefundQuote.Capture(booking, 0m));

        var results = await Task.WhenAll(Lifecycle(gateway.Object).RefundPaymentAsync(command),
            Lifecycle(gateway.Object).RefundPaymentAsync(command));
        results.Count(r => r.Succeeded).Should().Be(1);
        results.Single(r => !r.Succeeded).ErrorKind.Should().Be(RentalOperationErrorKind.Conflict);
        var stale = await Lifecycle(gateway.Object).RefundPaymentAsync(command);
        stale.Succeeded.Should().BeFalse();
        stale.ErrorMessage.Should().Be(RefundQuote.Changed);

        await using var db = pg.CreateDbContext().RequireTenant(_shop);
        var current = await db.Rentals.AsNoTracking().SingleAsync();
        current.PaidAmount.Should().Be(0m);
        current.PaymentStatus.Should().Be("DepositPaid");
        current.ReturnDepositRefund.Should().BeNull();
        current.DepositPaidAtUtc.Should().Be(booking.DepositPaidAtUtc);
        gateway.Invocations.Should().BeEmpty();
    }

    [Fact]
    public async Task ReversingACardPayment_PreservesRedeemedVouchersAndTheirBookingDate()
    {
        var booking = Booking(100m, "Paid");
        booking.PaymentMethod = "Card";
        booking.PaidAtUtc = Now;
        await SeedAsync([booking]);
        await using var db = pg.CreateDbContext().RequireTenant(_shop);
        db.VoucherRedemptions.AddRange(Redemption(booking.Id, 10m, Now.AddDays(-4)),
            Redemption(booking.Id, 25m, Now.AddDays(-2)));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var page = await PaymentRegister.ReadAsync(db, new PaymentSelection.All(), null, null, 1, Now);
        var row = page.Entries.Should().ContainSingle().Subject;
        row.VoucherAmount.Should().Be(35m);
        var quote = RefundQuote.Capture(row.Rental, row.VoucherAmount);
        quote.PaidWithMoney.Should().Be(65m);
        Assert.True(quote.Target is RefundTarget.RentalFee { Amount: 65m, Online: false });

        var gateway = new Mock<IPaymentGateway>(MockBehavior.Strict);
        var lifecycle = Lifecycle(gateway.Object);
        var result = await lifecycle.RefundPaymentAsync(new RentalRefundPaymentCommand(_shop, booking.Id, Expected: quote));
        result.Succeeded.Should().BeTrue();
        result.Refunded.Should().BeFalse();
        var saved = await db.Rentals.AsNoTracking().SingleAsync();
        saved.PaidAmount.Should().Be(35m);
        saved.PaymentStatus.Should().Be("PartiallyPaid");
        saved.PaidAtUtc.Should().Be(Now.AddDays(-2));
        RentalGuards.GetOutstandingAmount(saved).Should().Be(65m);
        (await db.VoucherRedemptions.SumAsync(v => v.Amount)).Should().Be(35m);
        (await db.Vouchers.SumAsync(v => v.RemainingBalance)).Should().Be(0m);
        var again = await lifecycle.RefundPaymentAsync(new RentalRefundPaymentCommand(_shop, booking.Id));
        again.Succeeded.Should().BeFalse();
        again.ErrorKind.Should().Be(RentalOperationErrorKind.Conflict);
        gateway.Invocations.Should().BeEmpty();
    }

    [Fact]
    public async Task ChangedVoucherAmount_InvalidatesTheDisplayedRefundBeforeAnyGatewayCall()
    {
        var rental = Booking(100m, "Paid");
        rental.PaymentMethod = "Online";
        rental.PaymentIntentId = "online-fee-for-qa";
        rental.PaidAtUtc = Now;
        await SeedAsync([rental]);
        var before = RefundQuote.Capture(rental, 0m);
        await using var db = pg.CreateDbContext().RequireTenant(_shop);
        db.VoucherRedemptions.Add(Redemption(rental.Id, 25m, Now.AddDays(-1)));
        await db.SaveChangesAsync();
        var gateway = new Mock<IPaymentGateway>(MockBehavior.Strict);
        var result = await Lifecycle(gateway.Object).RefundPaymentAsync(new RentalRefundPaymentCommand(
            _shop, rental.Id, Expected: before));

        result.Succeeded.Should().BeFalse();
        result.ErrorKind.Should().Be(RentalOperationErrorKind.Conflict);
        gateway.Invocations.Should().BeEmpty();
        (await db.Rentals.AsNoTracking().SingleAsync()).PaidAmount.Should().Be(100m);
    }

    [Fact]
    public void ZeroFeeAndVoucherOnlyBookings_NeverOfferACashRefund()
    {
        var free = Booking(0m, "DiscountCovered");
        free.TotalAmount = 0m;
        RefundQuote.Capture(free, 0m).CanRefund.Should().BeFalse();
        var voucher = Booking(100m, "VoucherPaid");
        RefundQuote.Capture(voucher, 0m).CanRefund.Should().BeFalse();
        voucher.DepositAmount = 35m;
        voucher.DepositPaidAtUtc = Now;
        voucher.PaymentIntentId = "online-deposit-for-qa";
        var withDeposit = RefundQuote.Capture(voucher, 100m);
        withDeposit.CanRefund.Should().BeTrue();
        Assert.True(withDeposit.Target is RefundTarget.SecurityDeposit { Amount: 35m, Online: true });
    }

    private RentalLifecycleService Lifecycle(IPaymentGateway gateway) =>
        new(new Factory(pg), gateway, Mock.Of<ICustomerTrustCalculator>(), Mock.Of<IAuditLogger>(),
            Mock.Of<IRentalNotificationService>(), NullLogger<RentalLifecycleService>.Instance);

    private VoucherRedemption Redemption(Guid rentalId, decimal amount, DateTime at) => new()
    {
        Id = Guid.NewGuid(), TenantId = _shop, RentalId = rentalId, Amount = amount, RedeemedAtUtc = at,
        Voucher = new Voucher
        {
            Id = Guid.NewGuid(), Code = $"TEST-{Guid.NewGuid():N}"[..20], TenantId = _shop,
            InitialBalance = amount, RemainingBalance = 0m, Status = VoucherStatus.FullyRedeemed
        }
    };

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
