using System.Net;
using SportRental.Infrastructure.Domain;
using Stripe;

namespace SportRental.Admin.Payments;

internal closed record class RefundAnswer
{
    internal sealed record Approved(string? Reference) : RefundAnswer;
    internal sealed record Waiting(string? Reference) : RefundAnswer;
    /// <param name="Code">Kod operatora do dziennika, bez danych klienta.</param>
    internal sealed record Rejected(string Reason = "Operator odrzucił zwrot. Rozliczenie nie zostało zmienione.", string? Code = null) : RefundAnswer;
}

internal interface ITrackedRentalRefunds
{
    Task<RefundAnswer> SendOrCheckAsync(Guid tenant, PendingRentalRefund claim, bool firstAttempt, CancellationToken ct);
}

public sealed partial class StripePaymentGateway
{
    private const string NotSent = "Nie udało się potwierdzić danych płatności. Nie wysłano zlecenia zwrotu.";
    private const string OperationField = "rentspot_refund";
    // Stripe v1 may remove an idempotency key after 24 hours. Never send a
    // new POST near that boundary, even if a customer reopens an old booking.
    internal static readonly TimeSpan ReplayLimit = TimeSpan.FromHours(23);

    async Task<RefundAnswer> ITrackedRentalRefunds.SendOrCheckAsync(
        Guid tenant, PendingRentalRefund claim, bool firstAttempt, CancellationToken ct)
    {
        if (firstAttempt && string.IsNullOrWhiteSpace(_options.SecretKey))
            return new RefundAnswer.Rejected(NotSent);

        var (intents, refunds) = GetServices();
        return await SendOrCheckAsync(intents, refunds, tenant, claim, firstAttempt, ct);
    }

    internal static async Task<RefundAnswer> SendOrCheckAsync(
        PaymentIntentService intents, RefundService refunds, Guid tenant,
        PendingRentalRefund claim, bool firstAttempt, CancellationToken ct)
    {
        PaymentIntent intent;
        try
        {
            intent = await intents.GetAsync(claim.PaymentId, cancellationToken: ct);
        }
        catch (Exception ex) when (firstAttempt && ex is StripeException or HttpRequestException or OperationCanceledException)
        {
            // No POST has been attempted. A failed preflight need not block the booking.
            return new RefundAnswer.Rejected(NotSent);
        }

        if (intent.Id != claim.PaymentId || !VerifyTenantOwnership(intent, tenant))
            return firstAttempt ? new RefundAnswer.Rejected(NotSent) : new RefundAnswer.Waiting(claim.ProviderReference);

        // A known refund may still be pending. Fetch its current status instead
        // of replaying the response cached for the original POST.
        if (claim.ProviderReference is { } reference)
        {
            var current = await refunds.GetAsync(reference, cancellationToken: ct);
            return InspectRefund(current, claim);
        }

        var operation = claim.ProviderKey();
        if (!firstAttempt)
        {
            var query = new RefundListOptions { PaymentIntent = intent.Id, Limit = 100 };
            while (true)
            {
                var page = await refunds.ListAsync(query, cancellationToken: ct);
                var prior = page.Data.FirstOrDefault(r => r.Metadata?.GetValueOrDefault(OperationField) == operation);
                if (prior is not null)
                    return InspectRefund(prior, claim);
                if (!page.HasMore)
                    break;
                var cursor = page.Data.LastOrDefault()?.Id;
                if (string.IsNullOrWhiteSpace(cursor) || cursor == query.StartingAfter)
                    return new RefundAnswer.Waiting(null);
                query.StartingAfter = cursor;
            }
        }

        // A verified payment that could never have been used for this refund
        // also ends recovery after a crash between preflight and ticket removal.
        if (intent.Status is "canceled" or "requires_payment_method" or "requires_confirmation" or
            "requires_action" or "processing" or "requires_capture" ||
            !string.IsNullOrWhiteSpace(intent.Currency) && !string.Equals(intent.Currency, "pln", StringComparison.OrdinalIgnoreCase))
            return new RefundAnswer.Rejected(NotSent);

        // A missing record after the idempotency window is not proof of failure.
        // Leave the ticket for reconciliation and allow read-only checks.
        if (DateTime.UtcNow - claim.StartedAtUtc >= ReplayLimit)
            return new RefundAnswer.Waiting(null);

        if (intent.Status != "succeeded" || !string.Equals(intent.Currency, "pln", StringComparison.OrdinalIgnoreCase))
            return firstAttempt ? new RefundAnswer.Rejected(NotSent) : new RefundAnswer.Waiting(null);

        var options = StripeCheckoutOptionsBuilder.BuildRefundCreateOptions(intent, claim.Amount, "requested_by_customer");
        options.Metadata = new Dictionary<string, string> { [OperationField] = operation };
        try
        {
            var sent = await refunds.CreateAsync(options, new RequestOptions { IdempotencyKey = operation }, ct);
            return InspectRefund(sent, claim);
        }
        catch (StripeException ex) when (ex.StripeError?.Code == "charge_already_refunded")
        {
            // Cała wpłata wróciła już wcześniej, np. zwrócono ją w panelu Stripe. Klient ma swoje pieniądze.
            return new RefundAnswer.Approved(null);
        }
        catch (StripeException ex) when (
            ex.HttpStatusCode == HttpStatusCode.BadRequest && ex.StripeError?.Type == "invalid_request_error" ||
            ex.HttpStatusCode == HttpStatusCode.PaymentRequired && ex.StripeError?.Type == "card_error")
        {
            // A definite refusal of this same POST also ends a retry. Conflicts,
            // idempotency mismatches, timeouts and 5xx keep the existing ticket.
            return new RefundAnswer.Rejected(Code: ex.StripeError?.Code);
        }
    }

    internal static RefundAnswer InspectRefund(Refund refund, PendingRentalRefund claim)
    {
        if (string.IsNullOrWhiteSpace(refund.Id) ||
            claim.ProviderReference is { } reference && reference != refund.Id ||
            refund.PaymentIntentId != claim.PaymentId ||
            refund.Metadata?.GetValueOrDefault(OperationField) != claim.ProviderKey() ||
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
