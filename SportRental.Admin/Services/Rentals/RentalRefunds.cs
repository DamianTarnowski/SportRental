using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using SportRental.Admin.Payments;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;
using SportRental.Shared.Formatting;

namespace SportRental.Admin.Services.Rentals;

internal sealed record RefundApproved(Guid AttemptId);
internal sealed record RefundBlocked(string Message, RentalOperationErrorKind Kind = RentalOperationErrorKind.Conflict)
{
    internal RentalOperationResult For(Rental rental) => RentalOperationResult.Fail(Kind, Message, rental.Status);
}
internal union RefundAdmission(RefundApproved, RefundBlocked);

/// <summary>
/// All three refund paths reserve the same rental row. A payment intent can
/// hold deposits for several shops, so waiting until after HTTP to arbitrate
/// would allow different operations to return the same deposit twice.
/// </summary>
internal static class RentalRefunds
{
    internal const string InProgress = "Trwa rozliczanie zwrotu. Sprawdź jego stan przed kolejną zmianą wynajmu.";
    internal const string Pending = "Czekamy na potwierdzenie zwrotu. Ponów tę samą czynność po 90 sekundach, aby sprawdzić wynik.";
    internal const string Reconcile = "Nie znamy wyniku zwrotu. Możemy już tylko sprawdzić jego stan. Wypożyczalnia powinna uzgodnić płatność z operatorem.";
    internal static readonly TimeSpan RetryAfter = TimeSpan.FromSeconds(90);
    private sealed record Reserved(PendingRentalRefund Claim, bool First);
    private union Reservation(Reserved, RefundBlocked);

    internal static string CancellationKey(Guid id) => $"cancel-rental:{id:N}";
    internal static string ReturnKey(Guid id) => $"return-deposit:{id:N}";

    internal static string? Notice(Rental rental)
    {
        if (rental.PendingRefund is not { } pending)
            return null;
        var action = pending.Key == CancellationKey(rental.Id) ? "anulowanie rezerwacji"
            : pending.Key == ReturnKey(rental.Id) ? "przyjęcie zwrotu sprzętu"
            : "zwrot w płatnościach";
        var summary = $"Zwrot {pending.Amount.Pln()} · {action}.";
        if (NeedsReconciliation(pending))
            return $"{summary} {Reconcile} Numer sprawy {pending.OperationId:N}.";
        return $"{summary} Czekamy na potwierdzenie operatora.";
    }

    internal static bool MayCommit(Rental rental, Guid? attemptId) => rental.PendingRefund?.AttemptId == attemptId;

    internal static async Task<RefundAdmission> SendAsync(
        IDbContextFactory<ApplicationDbContext> factory, IPaymentGateway gateway, ILogger logger, Rental before,
        decimal amount, string key, CancellationToken ct, RefundQuote? expected = null, bool beforePickup = false,
        PendingReturnDetails? equipment = null, CancellationNote? cancellation = null)
    {
        if (amount <= 0m || amount != decimal.Round(amount, 2) || string.IsNullOrWhiteSpace(before.PaymentIntentId))
            return new RefundBlocked("Sprawdź kwotę i źródło zwrotu.", RentalOperationErrorKind.ValidationError);

        var admission = await PostgresSerializationRetry.ExecuteConditionalAsync<Reservation>(
            factory, async (db, postgres, token) =>
            {
                var rental = await LockAsync(db, postgres, before.Id, before.TenantId, token);
                if (rental is null || !Matches(rental, before) ||
                    expected is not null && await RefundQuote.ReadAsync(db, rental, token) != expected)
                    return (new RefundBlocked(RefundQuote.Changed), false);

                var now = DateTime.UtcNow;
                var pending = rental.PendingRefund;
                if (pending?.AttemptId != before.PendingRefund?.AttemptId)
                    return (new RefundBlocked(pending is null ? RefundQuote.Changed : InProgress), false);
                if (pending is not null)
                {
                    if (pending.Key != key || pending.Amount != amount || pending.PaymentId != before.PaymentIntentId ||
                        pending.Equipment != equipment)
                        return (new RefundBlocked(Notice(rental)!), false);
                    if (now - pending.AttemptedAtUtc < RetryAfter)
                        return (new RefundBlocked(NeedsReconciliation(pending) ? Reconcile : Pending), false);
                }
                else if (beforePickup && rental.StartDateUtc <= now)
                {
                    return (new RefundBlocked("Minęła godzina odbioru. Skontaktuj się z wypożyczalnią."), false);
                }

                var claim = new PendingRentalRefund(Guid.NewGuid(), pending?.OperationId ?? Guid.NewGuid(), key, amount, before.PaymentIntentId,
                    pending?.StartedAtUtc ?? now, now, pending?.ProviderReference, equipment, pending?.Cancellation ?? cancellation);
                rental.PendingRefund = claim;
                await db.SaveChangesAsync(token);
                return (new Reserved(claim, pending is null), true);
            }, before.TenantId, cancellationToken: ct);

        if (admission is not Reserved reserved)
            return admission is RefundBlocked refusal ? refusal : new RefundBlocked(InProgress);

        // No DbContext or database transaction is held across this call. The
        // persisted ticket protects recovery after a disconnect or process loss.
        var claim = reserved.Claim;
        var reply = await TransferAsync(gateway, logger, before.TenantId, before.Id, claim, reserved.First);

        // Save a known refund id even before the business transaction so a
        // restart can check it by GET. Release only after an explicit rejection.
        var reference = reply switch
        {
            RefundAnswer.Approved approved => approved.Reference,
            RefundAnswer.Waiting waiting => waiting.Reference,
            RefundAnswer.Rejected => null
        };
        if (reply is RefundAnswer.Rejected || reference != claim.ProviderReference)
        {
            using var saveTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            try
            {
                var stored = await PostgresSerializationRetry.ExecuteConditionalAsync(
                    factory, async (db, postgres, token) =>
                    {
                        var current = await LockAsync(db, postgres, before.Id, before.TenantId, token);
                        if (current?.PendingRefund?.AttemptId != claim.AttemptId)
                            return (false, false);
                        current.PendingRefund = reply is RefundAnswer.Rejected
                            ? null : claim with { ProviderReference = reference };
                        await db.SaveChangesAsync(token);
                        return (true, true);
                    }, before.TenantId, cancellationToken: saveTimeout.Token);
                if (!stored)
                    return new RefundBlocked(InProgress);
            }
            catch (Exception ex) when (ex is OperationCanceledException or TimeoutException or DbException or DbUpdateException)
            {
                logger.LogWarning(ex, "Unable to persist the refund response for rental {RentalId}", before.Id);
                return new RefundBlocked(NeedsReconciliation(claim) ? Reconcile : Pending, RentalOperationErrorKind.PaymentGatewayFailure);
            }
        }

        return reply switch
        {
            RefundAnswer.Approved => new RefundApproved(claim.AttemptId),
            RefundAnswer.Waiting waiting => new RefundBlocked(waiting.Reference is null && NeedsReconciliation(claim)
                ? Reconcile : Pending, RentalOperationErrorKind.PaymentGatewayFailure),
            RefundAnswer.Rejected rejected => new RefundBlocked(rejected.Reason,
                RentalOperationErrorKind.PaymentGatewayFailure)
        };
    }

    /// <summary>Send a reserved refund to the provider. Anything short of a clear answer keeps the reservation.</summary>
    internal static async Task<RefundAnswer> TransferAsync(
        IPaymentGateway gateway, ILogger logger, Guid tenantId, Guid subjectId, PendingRentalRefund claim, bool first)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            if (gateway is ITrackedRentalRefunds tracked)
            {
                var answer = await tracked.SendOrCheckAsync(tenantId, claim, first, timeout.Token);
                if (answer is RefundAnswer.Rejected rejected)
                    logger.LogWarning("Refund for {SubjectId} was not sent or was refused ({Code}): {Reason}", subjectId, rejected.Code ?? "none", rejected.Reason);
                return answer;
            }
            if (claim.ProviderReference is not null || DateTime.UtcNow - claim.StartedAtUtc >= StripePaymentGateway.ReplayLimit)
                return new RefundAnswer.Waiting(claim.ProviderReference);

            var sent = await gateway.RefundPaymentAsync(tenantId, claim.PaymentId,
                claim.Amount, "requested_by_customer", claim.Key).WaitAsync(timeout.Token);
            return sent ? new RefundAnswer.Approved(null) : new RefundAnswer.Rejected();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Unconfirmed refund for {SubjectId}; retaining the reservation", subjectId);
            return new RefundAnswer.Waiting(claim.ProviderReference);
        }
    }

    internal static bool NeedsReconciliation(PendingRentalRefund pending) =>
        pending.ProviderReference is null && DateTime.UtcNow - pending.StartedAtUtc >= StripePaymentGateway.ReplayLimit;

    private static bool Matches(Rental current, Rental before) =>
        current.CustomerId == before.CustomerId && current.MarketplaceOrderId == before.MarketplaceOrderId &&
        current.Status == before.Status && current.IssuedAtUtc == before.IssuedAtUtc &&
        current.ReturnedAtUtc == before.ReturnedAtUtc && current.StartDateUtc == before.StartDateUtc &&
        current.EndDateUtc == before.EndDateUtc && current.PaymentIntentId == before.PaymentIntentId &&
        current.DepositPaidAtUtc == before.DepositPaidAtUtc && current.DepositAmount == before.DepositAmount &&
        current.ReturnDepositRefund == before.ReturnDepositRefund && current.PaymentMethod == before.PaymentMethod &&
        FeeToCollect.Capture(current) == FeeToCollect.Capture(before);

    private static Task<Rental?> LockAsync(
        ApplicationDbContext db, bool postgres, Guid id, Guid tenantId, CancellationToken ct) =>
        postgres
            ? db.Rentals.FromSqlInterpolated($"SELECT * FROM \"Rentals\" WHERE \"Id\" = {id} AND \"TenantId\" = {tenantId} FOR UPDATE")
                .SingleOrDefaultAsync(ct)
            : db.Rentals.SingleOrDefaultAsync(r => r.Id == id && r.TenantId == tenantId, ct);
}
