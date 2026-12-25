using System.Net;
using SportRental.Infrastructure.Domain;
using Stripe;

namespace SportRental.Admin.Payments;

internal closed record class RefundAnswer
{
    internal sealed record Approved(string? Reference) : RefundAnswer;
    internal sealed record Waiting(string? Reference) : RefundAnswer;
    internal sealed record Rejected : RefundAnswer;
}

internal interface ITrackedRentalRefunds
{
    Task<RefundAnswer> SendOrCheckAsync(Guid tenant, PendingRentalRefund claim, bool firstAttempt, CancellationToken ct);
}

public sealed partial class StripePaymentGateway
{
    private const string OperationField = "rentspot_refund";
    // Stripe v1 may remove an idempotency key after 24 hours. Never send a
    // new POST near that boundary, even if a customer reopens an old booking.
    internal static readonly TimeSpan ReplayLimit = TimeSpan.FromHours(23);

    async Task<RefundAnswer> ITrackedRentalRefunds.SendOrCheckAsync(
        Guid tenant, PendingRentalRefund claim, bool firstAttempt, CancellationToken ct)
    {
        var (intents, refunds) = GetServices();
        var intent = await intents.GetAsync(claim.PaymentId, cancellationToken: ct);
        if (!VerifyTenantOwnership(intent, tenant) || intent.Status != "succeeded")
            return firstAttempt ? new RefundAnswer.Rejected() : new RefundAnswer.Waiting(claim.ProviderReference);

        // A known refund may still be pending. Fetch its current status instead
        // of replaying the response cached for the original POST.
        if (claim.ProviderReference is { } reference)
        {
            var current = await refunds.GetAsync(reference, cancellationToken: ct);
            return InspectRefund(current, claim);
        }

        if (!firstAttempt)
        {
            var recent = await refunds.ListAsync(new RefundListOptions
            {
                PaymentIntent = intent.Id,
                Limit = 100
            }, cancellationToken: ct);
            var prior = recent.Data.FirstOrDefault(r => r.Metadata?.GetValueOrDefault(OperationField) == claim.Key);
            if (prior is not null)
                return InspectRefund(prior, claim);
        }

        if (DateTime.UtcNow - claim.StartedAtUtc >= ReplayLimit)
            return new RefundAnswer.Waiting(null);

        var options = StripeCheckoutOptionsBuilder.BuildRefundCreateOptions(intent, claim.Amount, "requested_by_customer");
        options.Metadata = new Dictionary<string, string> { [OperationField] = claim.Key };
        try
        {
            var sent = await refunds.CreateAsync(options,
                new RequestOptions { IdempotencyKey = claim.Key }, ct);
            return InspectRefund(sent, claim);
        }
        catch (StripeException ex) when (firstAttempt && ex.HttpStatusCode == HttpStatusCode.BadRequest &&
            ex.StripeError?.Type == "invalid_request_error")
        {
            // A rejected initial request has no earlier ambiguous attempt.
            return new RefundAnswer.Rejected();
        }
    }

    internal static RefundAnswer InspectRefund(Refund refund, PendingRentalRefund claim)
    {
        if (string.IsNullOrWhiteSpace(refund.Id) ||
            claim.ProviderReference is { } reference && reference != refund.Id ||
            refund.PaymentIntentId != claim.PaymentId ||
            refund.Metadata?.GetValueOrDefault(OperationField) != claim.Key ||
            refund.Amount != decimal.Round(claim.Amount * 100m, 0, MidpointRounding.AwayFromZero) ||
            !string.Equals(refund.Currency, "pln", StringComparison.OrdinalIgnoreCase))
            return new RefundAnswer.Waiting(claim.ProviderReference);

        return refund.Status switch
        {
            "succeeded" => new RefundAnswer.Approved(refund.Id),
            "failed" or "canceled" => new RefundAnswer.Rejected(),
            _ => new RefundAnswer.Waiting(refund.Id)
        };
    }
}
