using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;
using SportRental.Shared.Legal;
using SportRental.Shared.Models;

namespace SportRental.Admin.Payments;

internal union CheckoutClaim(CheckoutSession, ReservationRefused, PurchaseSettled);

/// <summary>
/// Bind exactly the previously validated holds to an immutable quote before calling Stripe.
/// A competing cart edit rotates the hold IDs. Whichever operation commits first wins.
/// </summary>
internal static class CheckoutReservations
{
    public static async Task<CheckoutClaim> ClaimAsync(
        IDbContextFactory<ApplicationDbContext> factory, CheckoutRentalPayload payload,
        IReadOnlyCollection<ReservationHold> validated, Guid? accountId, CancellationToken ct)
    {
        var ids = payload.HoldIds.Distinct().Order().ToArray();
        // Goods alone reserve nothing: their stock is taken when the payment is finalized.
        if (ids.Length == 0 && payload.Tenants.Count > 0 || ids.Length != payload.HoldIds.Count || ids.Length != validated.Count ||
            !ids.SequenceEqual(validated.Select(h => h.Id).Order()))
            return new ReservationRefused("Sprawdź pozycje rezerwacji przed płatnością.");

        var expected = validated.ToDictionary(h => h.Id);
        try
        {
            return await PostgresSerializationRetry.ExecuteConditionalAsync<CheckoutClaim>(
                factory, async (db, _, token) =>
                {
                    db.EnableSystemCrossTenantAccess();
                    var now = DateTime.UtcNow;
                    var holds = await db.ReservationHolds
                        .Where(h => ids.Contains(h.Id) && h.ExpiresAtUtc > now)
                        .OrderBy(h => h.Id)
                        .ToListAsync(token);
                    if (holds.Count != ids.Length || holds.Any(h => !Matches(expected[h.Id], h)))
                        return (new ReservationRefused("Rezerwacja zmieniła się lub wygasła. Odśwież koszyk."), false);
                    var owners = holds.Select(h => h.CheckoutSessionId).Distinct().ToArray();
                    if (owners.Length > 1)
                        return (new ReservationRefused("Trwa już płatność za część tej rezerwacji."), false);
                    var owner = owners.FirstOrDefault();

                    // Goods reserve nothing, so only the purchase id shows that this cart was paid or is being paid elsewhere.
                    List<CheckoutSession> attempts = payload.PurchaseId is Guid purchase
                        ? await db.CheckoutSessions.Where(s => s.PurchaseId == purchase).ToListAsync(token) : [];
                    if (attempts.Any(s => s.IsProcessed && !CheckoutProviderState.WasReleased(s)))
                        return (new PurchaseSettled(), false);
                    // The provider's answer was lost and nobody ever saw the payment link, so an expired attempt cannot be paid.
                    foreach (var lost in attempts.Where(s => !s.IsProcessed && string.IsNullOrEmpty(s.StripeSessionId) && s.ExpiresAtUtc <= now))
                        (lost.IsProcessed, lost.FailureReason) = (true, CheckoutProviderState.Expired);

                    // Existing claims always resume the same provider reference. A
                    // confirmed, unpaid, terminal session permits a fresh payment.
                    var open = attempts.Where(s => !s.IsProcessed).ToList();
                    var session = owner is Guid current
                        ? await db.CheckoutSessions.SingleAsync(s => s.Id == current, token)
                        : open.FirstOrDefault() ?? await db.CheckoutSessions.SingleOrDefaultAsync(s => s.IdempotencyKey == payload.IdempotencyKey, token);
                    if (open.Exists(s => s.Id != session?.Id))
                        return (new ReservationRefused("Trwa poprzednia płatność za te towary. Spróbuj ponownie za chwilę."), false);
                    var newId = Guid.NewGuid();
                    var key = session?.IdempotencyKey ?? payload.IdempotencyKey;
                    if (session is { IsProcessed: true })
                    {
                        if (owner.HasValue || !CheckoutProviderState.WasReleased(session))
                            return (new ReservationRefused("Ta płatność została już rozliczona."), false);
                        key = CheckoutIdempotencyKey.Create(payload.Customer.CustomerId, [.. ids, newId]);
                        session = null;
                    }

                    var json = JsonSerializer.Serialize(payload with { IdempotencyKey = key });
                    if (session is null)
                    {
                        session = new CheckoutSession
                        {
                            Id = newId, IdempotencyKey = key, PayloadJson = json, PurchaseId = payload.PurchaseId,
                            CreatedAtUtc = now, ExpiresAtUtc = now.AddMinutes(40),
                            AcceptedTermsVersion = LegalDocumentVersions.Terms,
                            AcknowledgedPrivacyVersion = LegalDocumentVersions.Privacy,
                            LegalAcceptedAtUtc = now
                        };
                        db.CheckoutSessions.Add(session);
                    }
                    else if (session.ExpiresAtUtc <= now || !string.Equals(session.PayloadJson, json, StringComparison.Ordinal))
                    {
                        return (new ReservationRefused("Dane zamówienia uległy zmianie. Sprawdź rezerwację w koszyku."), false);
                    }

                    if (string.IsNullOrWhiteSpace(session.StripeSessionId))
                    {
                        if (session.ProviderAttemptAtUtc > now.AddSeconds(-90))
                            return (new ReservationRefused("Trwa przygotowanie płatności. Spróbuj ponownie za chwilę."), false);
                        // Stripe requires at least 30 minutes at creation. Never
                        // change the original expiry under the same idempotency key.
                        if (session.CreatedAtUtc <= now.AddMinutes(-4))
                            return (new ReservationRefused("Nie udało się potwierdzić sesji płatności. Sprawdź status zamówienia przed ponowną próbą."), false);
                        session.ProviderAttemptAtUtc = now;
                    }

                    foreach (var hold in holds)
                    {
                        hold.CheckoutSessionId = session.Id;
                        hold.ExpiresAtUtc = session.ExpiresAtUtc;
                    }
                    if (accountId is Guid id)
                    {
                        var account = await db.Users.SingleOrDefaultAsync(u => u.Id == id, token);
                        if (account is not null && (account.AcceptedTermsVersion != LegalDocumentVersions.Terms ||
                            account.AcknowledgedPrivacyVersion != LegalDocumentVersions.Privacy || account.LegalAcceptedAtUtc is null))
                        {
                            account.AcceptedTermsVersion = LegalDocumentVersions.Terms;
                            account.AcknowledgedPrivacyVersion = LegalDocumentVersions.Privacy;
                            account.LegalAcceptedAtUtc = now;
                        }
                    }
                    await db.SaveChangesAsync(token);
                    return (session, true);
                }, cancellationToken: ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            return new ReservationRefused("Rezerwacja zmieniła się podczas płatności. Odśwież koszyk.");
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            return new ReservationRefused("Płatność dla tego koszyka jest już inicjowana. Spróbuj ponownie za chwilę.");
        }
    }

    /// <summary>
    /// A customer who came back from Stripe may change the goods, billing or notes without touching the reservation.
    /// Every open session then charges for the previous order and has to be closed before a new claim.
    /// </summary>
    public static async Task<IReadOnlyList<CheckoutSession>> FindOutdatedAsync(
        IDbContextFactory<ApplicationDbContext> factory, CheckoutRentalPayload payload,
        IReadOnlyCollection<ReservationHold> validated, CancellationToken ct)
    {
        var owners = validated.Select(h => h.CheckoutSessionId).Distinct().ToArray();
        if (owners.Length > 1)
            return [];
        await using var db = factory.CreateSystemDbContext();
        var (owner, purchase) = (owners.FirstOrDefault(), payload.PurchaseId);
        var open = await db.CheckoutSessions.AsNoTracking().Where(s => !s.IsProcessed && s.StripeSessionId != null && s.StripeSessionId != "" &&
            (s.Id == owner || owner == null && s.IdempotencyKey == payload.IdempotencyKey || purchase != null && s.PurchaseId == purchase)).ToListAsync(ct);
        return [.. open.Where(s => s.ExpiresAtUtc <= DateTime.UtcNow ||
            !string.Equals(s.PayloadJson, JsonSerializer.Serialize(payload with { IdempotencyKey = s.IdempotencyKey }), StringComparison.Ordinal))];
    }

    private static bool Matches(ReservationHold before, ReservationHold after) =>
        before.TenantId == after.TenantId && before.ProductId == after.ProductId && before.Quantity == after.Quantity &&
        before.StartDateUtc == after.StartDateUtc && before.EndDateUtc == after.EndDateUtc &&
        before.CustomerId == after.CustomerId && before.SessionId == after.SessionId;
}
