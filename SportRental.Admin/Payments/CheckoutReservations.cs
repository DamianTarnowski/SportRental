using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;
using SportRental.Shared.Legal;
using SportRental.Shared.Models;

namespace SportRental.Admin.Payments;

internal union CheckoutClaim(CheckoutSession, ReservationRefused);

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
        if (ids.Length == 0 || ids.Length != payload.HoldIds.Count || ids.Length != validated.Count ||
            !ids.SequenceEqual(validated.Select(h => h.Id).Order()))
            return new ReservationRefused("Sprawdź pozycje rezerwacji przed płatnością.");

        var json = JsonSerializer.Serialize(payload);
        var expected = validated.ToDictionary(h => h.Id);
        try
        {
            return await PostgresSerializationRetry.ExecuteConditionalAsync<CheckoutClaim>(
                factory, async (db, _, token) =>
                {
                    db.EnableSystemCrossTenantAccess();
                    var now = DateTime.UtcNow;
                    var session = await db.CheckoutSessions
                        .SingleOrDefaultAsync(s => s.IdempotencyKey == payload.IdempotencyKey, token);
                    if (session?.IsProcessed == true)
                        return (new ReservationRefused("Ta płatność została już rozliczona."), false);
                    if (session is not null && (session.ExpiresAtUtc <= now ||
                        !string.Equals(session.PayloadJson, json, StringComparison.Ordinal)))
                        return (new ReservationRefused("Dane zamówienia uległy zmianie. Sprawdź rezerwację w koszyku."), false);

                    var holds = await db.ReservationHolds
                        .Where(h => ids.Contains(h.Id) && h.ExpiresAtUtc > now)
                        .OrderBy(h => h.Id)
                        .ToListAsync(token);
                    if (holds.Count != ids.Length || holds.Any(h => !Matches(expected[h.Id], h)))
                        return (new ReservationRefused("Rezerwacja zmieniła się lub wygasła. Odśwież koszyk."), false);
                    if (holds.Any(h => h.CheckoutSessionId.HasValue && h.CheckoutSessionId != session?.Id))
                        return (new ReservationRefused("Trwa już płatność za część tej rezerwacji."), false);

                    if (session is null)
                    {
                        session = new CheckoutSession
                        {
                            Id = Guid.NewGuid(), IdempotencyKey = payload.IdempotencyKey, PayloadJson = json,
                            CreatedAtUtc = now, ExpiresAtUtc = now.AddMinutes(40),
                            AcceptedTermsVersion = LegalDocumentVersions.Terms,
                            AcknowledgedPrivacyVersion = LegalDocumentVersions.Privacy,
                            LegalAcceptedAtUtc = now
                        };
                        db.CheckoutSessions.Add(session);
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

    private static bool Matches(ReservationHold before, ReservationHold after) =>
        before.TenantId == after.TenantId && before.ProductId == after.ProductId && before.Quantity == after.Quantity &&
        before.StartDateUtc == after.StartDateUtc && before.EndDateUtc == after.EndDateUtc &&
        before.CustomerId == after.CustomerId && before.SessionId == after.SessionId;
}
