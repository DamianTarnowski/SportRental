using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using SportRental.Infrastructure.Data;
using SportRental.Admin.Payments;
using SportRental.Admin.Services.Guards;
using SportRental.Admin.Services.Rentals;
using SportRental.Admin.Services.Search;
using SportRental.Infrastructure.Domain;
using SportRental.Shared.Models;

namespace SportRental.Admin.Tests.Integration;

public sealed partial class PaymentRegisterPostgresTests
{
    [Fact]
    public async Task CustomerCancellationAndDeskRefundCannotSendTheSameDepositTwice()
    {
        var booking = WithDeposit();
        await SeedAsync([booking]);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = new Mock<IPaymentGateway>(MockBehavior.Strict);
        first.Setup(g => g.RefundPaymentAsync(_shop, booking.PaymentIntentId!, 60m, "requested_by_customer",
                RentalRefunds.CancellationKey(booking.Id)))
            .Returns(() => { entered.TrySetResult(); return release.Task; });
        var cancel = new RentalCancelCommand(booking.Id, _customer, false, false, Guid.Empty);
        var cancellation = Lifecycle(first.Object).CancelRentalAsync(cancel);

        await using var db = pg.CreateDbContext().RequireTenant(_shop);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var inFlight = await db.Rentals.AsNoTracking().SingleAsync();
            var ticket = inFlight.PendingRefund!;
            ticket.Key.Should().Be(RentalRefunds.CancellationKey(booking.Id));
            ticket.Amount.Should().Be(60m);
            inFlight.Status.Should().Be(RentalStatus.Confirmed);

            var second = new Mock<IPaymentGateway>(MockBehavior.Strict);
            var desk = Lifecycle(second.Object);
            var refund = await desk.RefundPaymentAsync(new(_shop, booking.Id, Expected: RefundQuote.Capture(booking, 0m)));
            refund.ErrorKind.Should().Be(RentalOperationErrorKind.Conflict);
            (await desk.CancelRentalAsync(cancel)).ErrorKind.Should().Be(RentalOperationErrorKind.Conflict);
            (await desk.ResumeRefundAsync(new(_shop, booking.Id, ticket.AttemptId))).ErrorKind.Should().Be(RentalOperationErrorKind.Conflict);
            (await desk.DeleteRentalAsync(new(_shop, booking.Id))).ErrorKind.Should().Be(RentalOperationErrorKind.Conflict);
            (await desk.IssueRentalAsync(new(_shop, booking.Id))).ErrorMessage.Should().Be(RentalRefunds.InProgress);
            var payment = await CounterPayment.RecordAsync(db, FeeToCollect.Capture(booking), "Cash", Now);
            Assert.True(payment is PaymentNotRecorded);
            second.Invocations.Should().BeEmpty();
        }
        finally
        {
            release.TrySetResult(true);
        }

        (await cancellation).Refunded.Should().BeTrue();
        var saved = await db.Rentals.AsNoTracking().SingleAsync();
        saved.Status.Should().Be(RentalStatus.Cancelled);
        saved.PendingRefund.Should().BeNull();
        saved.DepositPaidAtUtc.Should().BeNull();
        first.Invocations.Should().ContainSingle();
    }

    [Fact]
    public async Task LostReplyDuringEquipmentReturn_ResumesOriginalSettlementAndReleasesStockOnlyOnce()
    {
        var booking = WithDeposit();
        booking.Status = RentalStatus.Active;
        booking.IssuedAtUtc = Now;
        booking.PaidAmount = booking.TotalAmount;
        booking.PaidAtUtc = Now;
        booking.PaymentMethod = "Cash";
        booking.Items.Add(new RentalItem
        {
            Id = Guid.NewGuid(), Quantity = 1, PricePerDay = 100m, Subtotal = 100m,
            Product = new Product
            {
                Id = Guid.NewGuid(), TenantId = _shop, Name = "Narty", Sku = "N-123",
                DailyPrice = 100m, AvailableQuantity = 4, HowManyRented = 2
            }
        });
        await SeedAsync([booking]);
        var interrupted = new TrackedGateway((_, _) => throw new HttpRequestException("Reply missing."));
        var request = new RentalReturnCommand(_shop, booking.Id, "minor", "Rysa", DepositRefund: 50m,
            DamageCharge: 10m, TimelinessScore: 8, RateCustomer: true);
        var result = await Lifecycle(interrupted).ReturnRentalAsync(request);
        result.ErrorKind.Should().Be(RentalOperationErrorKind.PaymentGatewayFailure);

        await using var db = pg.CreateDbContext().RequireTenant(_shop);
        var ticket = await MakeRetryableAsync();
        ticket.Equipment.Should().Be(new PendingReturnDetails("minor", "Rysa", 10m, 8, 0, 0, true));
        ticket.Amount.Should().Be(50m);
        ticket.OperationId.Should().Be(interrupted.Calls.Single().OperationId);
        (await db.Products.AsNoTracking().SingleAsync()).HowManyRented.Should().Be(2);

        var confirmed = new TrackedGateway((_, _) => new RefundAnswer.Approved("re_return"));
        var desk = Lifecycle(confirmed);
        (await desk.ReturnRentalAsync(request with { ReturnNotes = "Inne" })).Succeeded.Should().BeFalse();
        (await desk.ReturnRentalAsync(request with { DepositRefund = 0m })).Succeeded.Should().BeFalse();
        (await desk.RefundPaymentAsync(new(_shop, booking.Id))).Succeeded.Should().BeFalse();
        (await desk.ResumeRefundAsync(new(Guid.NewGuid(), booking.Id, ticket.AttemptId))).ErrorKind.Should().Be(RentalOperationErrorKind.NotFound);
        confirmed.Calls.Should().BeEmpty();
        var resume = new ResumeRefundCommand(_shop, booking.Id, ticket.AttemptId);
        (await desk.ResumeRefundAsync(resume)).Succeeded.Should().BeTrue();
        (await desk.ResumeRefundAsync(resume)).ErrorKind.Should().Be(RentalOperationErrorKind.Conflict);
        (await desk.ReturnRentalAsync(request)).AlreadyProcessed.Should().BeTrue();
        var retry = confirmed.Calls.Should().ContainSingle().Subject;
        retry.ProviderKey().Should().Be(ticket.ProviderKey());
        retry.AttemptId.Should().NotBe(ticket.AttemptId);
        confirmed.FirstAttempts.Should().Equal(false);

        var saved = await db.Rentals.AsNoTracking().SingleAsync();
        saved.Status.Should().Be(RentalStatus.Completed);
        saved.PendingRefund.Should().BeNull();
        saved.ReturnNotes.Should().Contain("drobne uszkodzenia").And.Contain("Rysa");
        saved.ReturnDepositRefund.Should().Be(50m);
        saved.DamageCharge.Should().Be(10m);
        RentalGuards.GetOutstandingAmount(saved).Should().Be(0m);
        (await db.Products.AsNoTracking().SingleAsync()).HowManyRented.Should().Be(1);
        (await db.CustomerReviews.SingleAsync()).TimelinessScore.Should().Be(8);
    }

    [Fact]
    public async Task PendingRefundKeepsItsReceiptAndKnownFailureAllowsANewOperation()
    {
        var booking = WithDeposit();
        await SeedAsync([booking]);
        var command = new RentalRefundPaymentCommand(_shop, booking.Id, Expected: RefundQuote.Capture(booking, 0m));
        var pending = new TrackedGateway((_, _) => new RefundAnswer.Waiting("re_pending"));
        (await Lifecycle(pending).RefundPaymentAsync(command)).Succeeded.Should().BeFalse();
        var ticket = await MakeRetryableAsync();
        ticket.ProviderReference.Should().Be("re_pending");
        var refused = new TrackedGateway((_, _) => new RefundAnswer.Rejected());
        var old = new ResumeRefundCommand(_shop, booking.Id, ticket.AttemptId);
        (await Lifecycle(refused).ResumeRefundAsync(old)).ErrorKind.Should().Be(RentalOperationErrorKind.PaymentGatewayFailure);
        refused.Calls.Single().ProviderReference.Should().Be("re_pending");
        refused.Calls.Single().ProviderKey().Should().Be(ticket.ProviderKey());

        await using var db = pg.CreateDbContext().RequireTenant(_shop);
        var unchanged = await db.Rentals.AsNoTracking().SingleAsync();
        unchanged.PendingRefund.Should().BeNull();
        RentalGuards.IsDepositCollected(unchanged).Should().BeTrue();
        var fresh = new TrackedGateway((_, _) => new RefundAnswer.Approved("re_confirmed"));
        var result = await Lifecycle(fresh).RefundPaymentAsync(command);
        result.Succeeded.Should().BeTrue();
        fresh.Calls.Single().ProviderKey().Should().NotBe(ticket.ProviderKey());
        fresh.FirstAttempts.Should().Equal(true);
        (await Lifecycle(fresh).ResumeRefundAsync(old)).Succeeded.Should().BeFalse();
        fresh.Calls.Should().ContainSingle();
        (await db.Rentals.AsNoTracking().SingleAsync()).ReturnDepositRefund.Should().Be(60m);
    }

    [Fact]
    public async Task ExplicitDepositRefundDoesNotEraseALegacyRentalFee()
    {
        var booking = WithDeposit();
        booking.PaymentStatus = "Paid";
        booking.PaymentMethod = "Cash";
        await SeedAsync([booking]);
        var quote = RefundQuote.Capture(booking, 0m);
        quote.PaidWithMoney.Should().Be(100m);
        var gateway = new TrackedGateway((_, _) => new RefundAnswer.Approved("re_deposit"));
        var result = await Lifecycle(gateway).RefundPaymentAsync(new(_shop, booking.Id,
            Expected: quote, Requested: quote.DepositTarget));
        result.Refunded.Should().BeTrue();
        gateway.Calls.Single().Amount.Should().Be(60m);
        await using var db = pg.CreateDbContext().RequireTenant(_shop);
        var current = await db.Rentals.AsNoTracking().SingleAsync();
        current.PaidAmount.Should().Be(100m);
        current.ReturnDepositRefund.Should().Be(60m);
        current.PendingRefund.Should().BeNull();
        RentalGuards.GetOutstandingAmount(current).Should().Be(0m);
        RefundQuote.Capture(current, 0m).Target.Should().Be(new RefundTarget.RentalFee(100m, false));
    }

    [Fact]
    public async Task LostDatabaseConnectionAfterReceivingAnAnswerPreservesRecoveryAndProtectsTheNextAttempt()
    {
        var bookings = new[] { WithDeposit(), WithDeposit(), WithDeposit() };
        await SeedAsync(bookings);
        RefundAnswer[] replies =
        [
            new RefundAnswer.Approved("re_approved"), new RefundAnswer.Waiting("re_pending"), new RefundAnswer.Rejected()
        ];
        await using var db = pg.CreateDbContext().RequireTenant(_shop);
        for (var index = 0; index < bookings.Length; index++)
        {
            var booking = bookings[index];
            var factory = new Mock<IDbContextFactory<ApplicationDbContext>>(MockBehavior.Strict);
            var answered = false;
            factory.Setup(x => x.CreateDbContextAsync(It.IsAny<CancellationToken>()))
                .Returns(() => answered
                    ? Task.FromException<ApplicationDbContext>(new TimeoutException("Connection unavailable."))
                    : Task.FromResult(pg.CreateUnscopedDbContext()));
            var gateway = new TrackedGateway((_, _) =>
            {
                answered = true;
                return replies[index];
            });
            var key = RentalRefunds.CancellationKey(booking.Id);
            var result = await RentalRefunds.SendAsync(factory.Object, gateway, NullLogger.Instance, booking, 60m, key, default);
            Assert.True(result is RefundBlocked { Kind: RentalOperationErrorKind.PaymentGatewayFailure, Message: RentalRefunds.Pending });
            var current = await db.Rentals.AsNoTracking().SingleAsync(r => r.Id == booking.Id);
            current.PendingRefund!.OperationId.Should().Be(gateway.Calls.Single().OperationId);
            current.PendingRefund.ProviderReference.Should().BeNull();
            current.Status.Should().Be(RentalStatus.Confirmed);

            var competing = await RentalRefunds.SendAsync(new Factory(pg), gateway, NullLogger.Instance, booking, 60m, key, default);
            Assert.True(competing is RefundBlocked { Message: RentalRefunds.InProgress });
            gateway.Calls.Should().ContainSingle();
        }

        var pending = await PaymentRegister.ReadAsync(db, new PaymentSelection.Refunds(), null, null, 1, Now);
        pending.Counts.Refunds.Should().Be(3);
        pending.Total.Should().Be(3);
        pending.Entries.Should().OnlyContain(entry => entry.Rental.PendingRefund != null);
    }

    private Rental WithDeposit()
    {
        var booking = Booking(0m, "DepositPaid");
        booking.StartDateUtc = DateTime.UtcNow.Date.AddDays(10);
        booking.EndDateUtc = booking.StartDateUtc.AddDays(1);
        booking.Status = RentalStatus.Confirmed;
        booking.DepositPaidAtUtc = Now;
        booking.DepositAmount = 60m;
        booking.PaymentIntentId = "pi_deposit";
        return booking;
    }

    private async Task<PendingRentalRefund> MakeRetryableAsync()
    {
        await using var db = pg.CreateDbContext().RequireTenant(_shop);
        var rental = await db.Rentals.SingleAsync();
        var pending = rental.PendingRefund!;
        rental.PendingRefund = pending with
        {
            StartedAtUtc = DateTime.UtcNow.AddMinutes(-4),
            AttemptedAtUtc = DateTime.UtcNow.AddMinutes(-3)
        };
        await db.SaveChangesAsync();
        return rental.PendingRefund;
    }

    private sealed class TrackedGateway(Func<PendingRentalRefund, bool, RefundAnswer> answer) : IPaymentGateway, ITrackedRentalRefunds
    {
        public List<PendingRentalRefund> Calls { get; } = [];
        public List<bool> FirstAttempts { get; } = [];
        public Task<RefundAnswer> SendOrCheckAsync(Guid tenant, PendingRentalRefund claim, bool firstAttempt, CancellationToken ct)
        {
            Calls.Add(claim);
            FirstAttempts.Add(firstAttempt);
            return Task.FromResult(answer(claim, firstAttempt));
        }

        public Task<PaymentIntentDto> CreatePaymentIntentAsync(Guid tenantId, decimal amount, decimal depositAmount,
            string currency, Dictionary<string, string>? metadata = null) => throw new NotSupportedException();
        public Task<PaymentIntentDto?> GetPaymentIntentAsync(Guid tenantId, string id) => throw new NotSupportedException();
        public Task<bool> CapturePaymentAsync(Guid tenantId, string id) => throw new NotSupportedException();
        public Task<bool> CancelPaymentAsync(Guid tenantId, string id) => throw new NotSupportedException();
        public Task<bool> RefundPaymentAsync(Guid tenantId, string id, decimal? amount = null, string? reason = null,
            string? idempotencyKey = null) => throw new NotSupportedException();
    }
}
