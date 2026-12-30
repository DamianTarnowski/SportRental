using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Moq;
using SportRental.Admin.Payments;
using SportRental.Admin.Services.Guards;
using SportRental.Admin.Services.Rentals;
using SportRental.Admin.Services.Reports;
using SportRental.Admin.Services.Search;
using SportRental.Infrastructure.Domain;

namespace SportRental.Admin.Tests.Integration;

public sealed partial class PaymentRegisterPostgresTests
{
    [Fact]
    public async Task DamagePayment_SettlesOnlyTheExcessOnceAndReversalTargetsOneSpecificReceipt()
    {
        var booking = WithDeposit();
        booking.Status = RentalStatus.Active;
        booking.IssuedAtUtc = Now.AddDays(-2);
        booking.StartDateUtc = booking.IssuedAtUtc.Value;
        booking.EndDateUtc = Now;
        booking.DepositPaidAtUtc = booking.StartDateUtc.AddDays(-1);
        booking.PaidAmount = booking.TotalAmount;
        booking.PaidAtUtc = booking.StartDateUtc;
        booking.PaymentMethod = "Card";
        booking.PaymentStatus = "Paid";
        await SeedAsync([booking]);
        var gateway = new Mock<IPaymentGateway>(MockBehavior.Strict);
        var returned = await Lifecycle(gateway.Object).ReturnRentalAsync(
            new(_shop, booking.Id, "minor", "Naprawa", DepositRefund: 0m, DamageCharge: 95m));
        returned.Succeeded.Should().BeTrue();
        gateway.Invocations.Should().BeEmpty();

        await using var db = pg.CreateDbContext().RequireTenant(_shop);
        var open = await PaymentRegister.ReadAsync(db, new PaymentSelection.Damages(), null, null, 1, Now);
        open.Counts.Damages.Should().Be(1);
        var entry = open.Entries.Should().ContainSingle().Subject;
        entry.Rental.DepositAppliedToDamage.Should().Be(60m);
        var balance = DamageBalance.Capture(entry.Rental)!;
        balance.CoveredByDeposit.Should().Be(60m);
        balance.Due.Should().Be(35m);
        var actor = Guid.NewGuid();
        Task<CounterPaymentResult> Save(DamageBalance shown, DamageAction action) =>
            DamageSettlement.ApplyAsync(new Factory(pg), _shop, shown, action, Now, actor, "Kasjer");

        var concurrent = await Task.WhenAll(Save(balance, new DamageAction.Collect("Cash")),
            Save(balance, new DamageAction.Collect("BLIK")));
        concurrent.Count(x => x is PaymentRecorded).Should().Be(1);
        concurrent.Count(x => x is PaymentNotRecorded).Should().Be(1);
        var paid = await PaymentRegister.ReadAsync(db, new PaymentSelection.Paid(), null, null, 1, Now);
        paid.Counts.Damages.Should().Be(0);
        paid.Overview.PaidToday.Should().Be(0m, "a damage receipt is not a rental fee");
        paid.Overview.PaidThisMonth.Should().Be(0m);
        var saved = paid.Entries.Should().ContainSingle().Subject.Rental;
        saved.PaidAmount.Should().Be(100m);
        saved.PaidAtUtc.Should().Be(booking.StartDateUtc);
        saved.PaymentMethod.Should().Be("Card");
        saved.ReturnDepositRefund.Should().Be(0m);
        saved.DamagePayment!.Amount.Should().Be(35m);
        saved.DamagePayment.Method.Should().Be(concurrent[0] is PaymentRecorded ? "Cash" : "BLIK");
        RentalGuards.GetOutstandingAmount(saved).Should().Be(0m);
        var receipt = saved.DamagePayment;
        (await Lifecycle(gateway.Object).DeleteRentalAsync(new(_shop, booking.Id))).Succeeded.Should().BeFalse();
        var reverse = new DamageAction.Reverse(receipt.Id);
        var prior = DamageBalance.Capture(saved)!;
        Assert.True(await Save(prior, reverse) is PaymentRecorded);
        Assert.True(await Save(prior, reverse) is PaymentNotRecorded);
        var reverted = await db.Rentals.AsNoTracking().SingleAsync();
        reverted.DamagePayment.Should().BeNull();
        RentalGuards.GetOutstandingAmount(reverted).Should().Be(35m);

        Assert.True(await Save(DamageBalance.Capture(reverted)!, new DamageAction.Collect("Transfer")) is PaymentRecorded);
        var replacement = await db.Rentals.AsNoTracking().SingleAsync();
        replacement.DamagePayment!.Id.Should().NotBe(receipt.Id);
        Assert.True(await Save(DamageBalance.Capture(replacement)!, reverse) is PaymentNotRecorded);
        Assert.True(await Save(prior, reverse) is PaymentNotRecorded);
        var audit = await db.AuditLogs.AsNoTracking().Where(a => a.EntityId == booking.Id && a.Action!.StartsWith("DamagePayment"))
            .ToListAsync();
        audit.Should().HaveCount(3).And.OnlyContain(log => log.UserGuid == actor && log.TenantId == _shop);
        audit.Count(log => log.Message.Contains(receipt.Id.ToString("N"))).Should().Be(2);
        audit.Count(log => log.Action == "DamagePaymentReversed").Should().Be(1);
    }

    [Fact]
    public async Task UnpaidDepositCannotCoverDamageAndStaleOrOutOfScopeReceiptsAreRefused()
    {
        var rental = Booking(75m, "PartiallyPaid");
        rental.DepositAmount = 100m;
        rental.ReturnDepositRefund = 0m;
        rental.Status = RentalStatus.Completed;
        rental.DamageCharge = 45m;
        rental.ReturnedAtUtc = Now;
        await SeedAsync([rental]);
        var balance = DamageBalance.Capture(rental)!;
        var method = new DamageAction.Collect("Card");
        balance.CoveredByDeposit.Should().Be(0m);
        balance.Due.Should().Be(45m);
        RentalGuards.GetOutstandingAmount(rental).Should().Be(70m);
        var factory = new Factory(pg);
        Assert.True(await DamageSettlement.ApplyAsync(factory, Guid.NewGuid(), balance, method, Now, null, null) is PaymentNotRecorded);
        Assert.True(await DamageSettlement.ApplyAsync(factory, _shop, balance, new DamageAction.Collect("Stripe"), Now, null, null) is PaymentNotRecorded);

        await using var db = pg.CreateDbContext().RequireTenant(_shop);
        await db.Rentals.Where(r => r.Id == rental.Id).ExecuteUpdateAsync(set => set.SetProperty(r => r.DamageCharge, 35m));
        Assert.True(await DamageSettlement.ApplyAsync(factory, _shop, balance, method, Now, null, null) is PaymentNotRecorded);
        var updated = await db.Rentals.AsNoTracking().SingleAsync();
        updated.DamagePayment.Should().BeNull();
        (await db.AuditLogs.CountAsync()).Should().Be(0);
        Assert.True(await DamageSettlement.ApplyAsync(factory, _shop, DamageBalance.Capture(updated)!, method, Now, null, null) is PaymentRecorded);
        var latest = await db.Rentals.AsNoTracking().SingleAsync();
        latest.DamagePayment!.Amount.Should().Be(35m);
        RentalGuards.GetOutstandingAmount(latest).Should().Be(25m);
        var flow = await RentalCashFlow.ReadAsync(db, Now, new PaymentWindow.DueToday());
        flow.Totals.DueToday.Should().Be(25m);
        flow.Contributions[rental.Id].Should().Be(25m);
        Assert.True(await CounterPayment.RecordAsync(db, FeeToCollect.Capture(latest), "Cash", Now) is PaymentRecorded);
        var settled = await db.Rentals.AsNoTracking().SingleAsync();
        settled.PaidAmount.Should().Be(100m);
        settled.DamagePayment.Should().Be(latest.DamagePayment);
        RentalGuards.GetOutstandingAmount(settled).Should().Be(0m);
    }

    [Fact]
    public async Task ReturnRejectsInvalidMoneyBeforeRefundOrStockRelease()
    {
        var booking = WithDeposit();
        booking.Status = RentalStatus.Active;
        booking.IssuedAtUtc = Now;
        await SeedAsync([booking]);
        var gateway = new Mock<IPaymentGateway>(MockBehavior.Strict);
        var lifecycle = Lifecycle(gateway.Object);
        var request = new RentalReturnCommand(_shop, booking.Id, "minor", DepositRefund: 50m, DamageCharge: 10m);
        foreach (var invalid in new[]
        {
            request with { DamageCharge = -1m },
            request with { DamageCharge = 0.001m },
            request with { DepositRefund = 10.501m },
            request with { DamageCharge = decimal.MaxValue }
        })
            (await lifecycle.ReturnRentalAsync(invalid)).ErrorKind.Should().Be(RentalOperationErrorKind.ValidationError);
        gateway.Invocations.Should().BeEmpty();
        await using var db = pg.CreateDbContext().RequireTenant(_shop);
        var unchanged = await db.Rentals.AsNoTracking().SingleAsync();
        unchanged.ReturnedAtUtc.Should().BeNull();
        unchanged.PendingRefund.Should().BeNull();
        unchanged.Status.Should().Be(RentalStatus.Active);
    }
}
