using System.Net;
using AwesomeAssertions;
using Moq;
using SportRental.Admin.Payments;
using SportRental.Admin.Services.Rentals;
using SportRental.Infrastructure.Domain;
using Stripe;

namespace SportRental.Admin.Tests.Payments;

public sealed class StripeRefundReconciliationTests
{
    private readonly Guid _shop = Guid.NewGuid();
    private readonly PendingRentalRefund _claim = new(
        Guid.NewGuid(), Guid.NewGuid(), RentalRefunds.ReturnKey(Guid.NewGuid()),
        60m, "pi_deposit", DateTime.UtcNow.AddMinutes(-3), DateTime.UtcNow);
    private readonly Mock<PaymentIntentService> _intents = new(MockBehavior.Strict);
    private readonly Mock<RefundService> _refunds = new(MockBehavior.Strict);

    public StripeRefundReconciliationTests()
    {
        _intents.Setup(x => x.GetAsync(_claim.PaymentId, null, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PaymentIntent
            {
                Id = _claim.PaymentId, Currency = "pln", Status = "succeeded",
                Metadata = new() { ["tenant_id"] = _shop.ToString() }
            });
    }

    [Fact]
    public async Task OriginalPostAndRetryShareOneKeyButNewOperationHasItsOwnKey()
    {
        var next = _claim with { OperationId = Guid.NewGuid(), AttemptId = Guid.NewGuid() };
        var retry = _claim with { AttemptId = Guid.NewGuid() };
        var posts = new List<string>();
        ListNoRefunds();
        _refunds.Setup(r => r.CreateAsync(It.IsAny<RefundCreateOptions>(), It.IsAny<RequestOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((RefundCreateOptions options, RequestOptions request, CancellationToken _) =>
            {
                options.PaymentIntent.Should().Be(_claim.PaymentId);
                options.Amount.Should().Be(6000);
                options.Metadata["rentspot_refund"].Should().Be(request.IdempotencyKey);
                posts.Add(request.IdempotencyKey);
                return Receipt("pending", request.IdempotencyKey);
            });

        (await Process(_claim, first: true)).Should().Be(new RefundAnswer.Waiting("re_deposit"));
        (await Process(retry)).Should().Be(new RefundAnswer.Waiting("re_deposit"));
        (await Process(next, first: true)).Should().Be(new RefundAnswer.Waiting("re_deposit"));
        posts.Should().Equal(_claim.ProviderKey(), _claim.ProviderKey(), next.ProviderKey());
        posts[2].Should().NotBe(posts[0]);
    }

    [Fact]
    public async Task KnownRefundUsesLiveStatusEvenAfterTheReplayWindow()
    {
        var confirmed = _claim with { ProviderReference = "re_deposit", StartedAtUtc = DateTime.UtcNow.AddDays(-3) };
        _refunds.SetupSequence(x => x.GetAsync("re_deposit", null, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Receipt("requires_action"))
            .ReturnsAsync(Receipt("pending"))
            .ReturnsAsync(Receipt("succeeded"));
        (await Process(confirmed)).Should().Be(new RefundAnswer.Waiting("re_deposit"));
        (await Process(confirmed)).Should().Be(new RefundAnswer.Waiting("re_deposit"));
        (await Process(confirmed)).Should().Be(new RefundAnswer.Approved("re_deposit"));
        _refunds.Invocations.Select(x => x.Method.Name).Should().OnlyContain(m => m == "GetAsync");
    }

    [Fact]
    public async Task MissingReplyFindsMatchingRefundOnAnotherPageWithoutPostingAgain()
    {
        var cursors = new List<string?>();
        _refunds.Setup(r => r.ListAsync(It.IsAny<RefundListOptions>(), null, It.IsAny<CancellationToken>()))
            .ReturnsAsync((RefundListOptions options, RequestOptions? _, CancellationToken _) =>
            {
                options.PaymentIntent.Should().Be(_claim.PaymentId);
                cursors.Add(options.StartingAfter);
                return options.StartingAfter is null
                    ? new StripeList<Refund> { HasMore = true, Data = [new Refund { Id = "re_other", Status = "failed", Metadata = new() { ["rentspot_refund"] = "different-operation" } }] }
                    : new StripeList<Refund> { Data = [Receipt("succeeded")] };
            });

        var result = await Process(_claim with { StartedAtUtc = DateTime.UtcNow.AddDays(-2) });
        result.Should().Be(new RefundAnswer.Approved("re_deposit"));
        cursors.Should().Equal((string?)null, "re_other");
    }

    [Fact]
    public async Task AmbiguousOldRequestStaysReservedWhenProviderHasNoRecord()
    {
        ListNoRefunds();
        var expired = _claim with { StartedAtUtc = DateTime.UtcNow.AddHours(-25) };
        (await Process(expired)).Should().Be(new RefundAnswer.Waiting(null));
        _refunds.Invocations.Should().ContainSingle().Which.Method.Name.Should().Be("ListAsync");
        var rental = new Rental { PendingRefund = expired };
        RentalRefunds.Notice(rental).Should().Contain(RentalRefunds.Reconcile).And.Contain(_claim.OperationId.ToString("N"));
    }

    [Fact]
    public async Task ConfirmedRejectionOnRetryClearsTheTicketButIndeterminateErrorsDoNot()
    {
        ListNoRefunds();
        _refunds.SetupSequence(r => r.CreateAsync(It.IsAny<RefundCreateOptions>(), It.IsAny<RequestOptions>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new StripeException(HttpStatusCode.BadRequest, new StripeError { Type = "invalid_request_error" }, "Refused"))
            .ThrowsAsync(new StripeException(HttpStatusCode.PaymentRequired, new StripeError { Type = "card_error" }, "Declined"))
            .ThrowsAsync(new StripeException(HttpStatusCode.Conflict, new StripeError { Type = "idempotency_error" }, "Pending"))
            .ThrowsAsync(new StripeException(HttpStatusCode.InternalServerError, new StripeError { Type = "api_error" }, "Unknown"));

        (await Process(_claim)).Should().BeOfType<RefundAnswer.Rejected>();
        (await Process(_claim)).Should().BeOfType<RefundAnswer.Rejected>();
        await Assert.ThrowsAsync<StripeException>(() => Process(_claim));
        await Assert.ThrowsAsync<StripeException>(() => Process(_claim));
    }

    [Fact]
    public async Task PaymentAlreadyRefundedInStripeSettlesTheOrder()
    {
        ListNoRefunds();
        _refunds.Setup(r => r.CreateAsync(It.IsAny<RefundCreateOptions>(), It.IsAny<RequestOptions>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new StripeException(HttpStatusCode.BadRequest,
                new StripeError { Type = "invalid_request_error", Code = "charge_already_refunded" }, "Refunded"));

        (await Process(_claim, first: true)).Should().Be(new RefundAnswer.Approved(null));
    }

    [Fact]
    public async Task FailedInitialReadDoesNotFreezeTheBookingAndFailedRecoveryReadCannotReleaseIt()
    {
        _intents.Setup(x => x.GetAsync(_claim.PaymentId, null, null, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("Could not read payment."));
        (await Process(_claim, first: true)).Should().BeOfType<RefundAnswer.Rejected>();
        await Assert.ThrowsAsync<HttpRequestException>(() => Process(_claim));
        _refunds.Invocations.Should().BeEmpty();
    }

    [Fact]
    public void OnlyAnExactReceiptCanConfirmOrRejectTheTransfer()
    {
        var claim = _claim with { ProviderReference = "re_deposit" };
        foreach (var status in new[] { "failed", "canceled" })
            StripePaymentGateway.InspectRefund(Receipt(status), claim).Should().BeOfType<RefundAnswer.Rejected>();

        Action<Refund>[] changes =
        [
            r => r.PaymentIntentId = "pi_other",
            r => r.Id = "re_other",
            r => r.Metadata.Clear(),
            r => r.Amount = 5999,
            r => r.Currency = "eur",
            r => r.Status = "unknown"
        ];
        foreach (var change in changes)
        {
            var receipt = Receipt("succeeded");
            change(receipt);
            StripePaymentGateway.InspectRefund(receipt, claim).Should().Be(new RefundAnswer.Waiting("re_deposit"));
        }
    }

    [Fact]
    public void OnlineFeeExcludesVoucherAndNeverUsesTheMarketplaceDepositToRefundAnInStoreFee()
    {
        var rental = new Rental
        {
            Status = RentalStatus.Confirmed, TotalAmount = 100m, PaidAmount = 100m,
            PaymentMethod = "Voucher+Online", PaymentIntentId = _claim.PaymentId
        };
        RefundQuote.Capture(rental, 35m).Target.Should().Be(new RefundTarget.RentalFee(65m, true));
        rental.MarketplaceOrderId = Guid.NewGuid();
        RefundQuote.Capture(rental, 35m).Target.Should().Be(new RefundTarget.RentalFee(65m, false));
    }

    [Fact]
    public async Task RecoveryAfterPreflightFailureReleasesAnIneligiblePaymentOnlyAfterCheckingItsHistory()
    {
        ListNoRefunds();
        _intents.Setup(x => x.GetAsync(_claim.PaymentId, null, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PaymentIntent
            {
                Id = _claim.PaymentId, Currency = "pln", Status = "canceled",
                Metadata = new() { ["tenant_id"] = _shop.ToString() }
            });
        (await Process(_claim)).Should().BeOfType<RefundAnswer.Rejected>();
        _refunds.Invocations.Should().ContainSingle().Which.Method.Name.Should().Be("ListAsync");

        _refunds.Setup(r => r.ListAsync(It.IsAny<RefundListOptions>(), null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StripeList<Refund> { HasMore = true, Data = [] });
        (await Process(_claim)).Should().Be(new RefundAnswer.Waiting(null));
        _refunds.Invocations.Should().OnlyContain(call => call.Method.Name == "ListAsync");
    }

    private Refund Receipt(string status, string? operation = null) => new()
    {
        Id = "re_deposit", PaymentIntentId = _claim.PaymentId, Amount = 6000, Status = status, Currency = "pln",
        Metadata = new() { ["rentspot_refund"] = operation ?? _claim.ProviderKey() }
    };

    private void ListNoRefunds() => _refunds
        .Setup(r => r.ListAsync(It.IsAny<RefundListOptions>(), null, It.IsAny<CancellationToken>()))
        .ReturnsAsync(new StripeList<Refund> { Data = [] });

    private Task<RefundAnswer> Process(PendingRentalRefund claim, bool first = false) =>
        StripePaymentGateway.SendOrCheckAsync(_intents.Object, _refunds.Object, _shop, claim, first, CancellationToken.None);
}
