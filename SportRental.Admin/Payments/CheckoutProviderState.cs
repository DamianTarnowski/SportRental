using Microsoft.EntityFrameworkCore;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;
using SportRental.Shared.Models;

namespace SportRental.Admin.Payments;

internal union CheckoutLink(CheckoutSessionResponse, ReservationRefused);

/// <summary>Persist confirmed provider outcomes independently of the browser connection.</summary>
internal static class CheckoutProviderState
{
    private const string Rejected = "checkout.creation.rejected";
    public const string Expired = "checkout.session.expired";
    public const string Failed = "checkout.session.async_payment_failed";
    private static readonly TimeSpan StoreTimeout = TimeSpan.FromSeconds(15);

    public static bool WasReleased(CheckoutSession session) =>
        session.IsProcessed && session.FailureReason is Rejected or Expired or Failed;

    /// <summary>Płatności rozliczone i niezwrócone. Porzucona sesja też jest zamknięta, ale nikt za nią nie zapłacił.</summary>
    public static IQueryable<CheckoutSession> WherePaid(IQueryable<CheckoutSession> sessions) => sessions.Where(s =>
        s.IsProcessed && s.RefundedAtUtc == null && s.FailureReason != Rejected && s.FailureReason != Expired && s.FailureReason != Failed);

    public static async Task<CheckoutLink> RecordAsync(
        IDbContextFactory<ApplicationDbContext> factory, Guid checkoutId, Stripe.Checkout.Session provider)
    {
        if (string.IsNullOrWhiteSpace(provider.Id))
            return new ReservationRefused("Brak potwierdzenia sesji płatności. Spróbuj ponownie za chwilę.");

        using var timeout = new CancellationTokenSource(StoreTimeout);
        return await PostgresSerializationRetry.ExecuteConditionalAsync<CheckoutLink>(
            factory, async (db, _, ct) =>
            {
                db.EnableSystemCrossTenantAccess();
                var session = await db.CheckoutSessions.SingleAsync(s => s.Id == checkoutId, ct);
                if (session.IsProcessed ||
                    (session.StripeSessionId is not null && session.StripeSessionId != provider.Id))
                    return (new ReservationRefused("Sprawdź aktualny status płatności w swoich wynajmach."), false);

                session.StripeSessionId = provider.Id;
                var now = DateTime.UtcNow;
                if (provider.Status == "expired" && provider.PaymentStatus == "unpaid")
                {
                    await ReleaseAsync(db, session, Expired, now, ct);
                    return (new ReservationRefused("Sesja płatności wygasła. Wróć do koszyka i sprawdź termin."), true);
                }

                if (provider.ExpiresAt > now)
                {
                    session.ExpiresAtUtc = provider.ExpiresAt.AddMinutes(5);
                    var holds = await db.ReservationHolds.Where(h => h.CheckoutSessionId == session.Id).ToListAsync(ct);
                    foreach (var hold in holds)
                        hold.ExpiresAtUtc = session.ExpiresAtUtc;
                }
                await db.SaveChangesAsync(ct);

                if (provider.PaymentStatus == "paid" || provider.Status == "complete")
                    return (new ReservationRefused("Płatność jest już przetwarzana. Sprawdź status zamówienia."), true);
                if (provider.Status != "open" || provider.ExpiresAt <= now || string.IsNullOrWhiteSpace(provider.Url))
                    return (new ReservationRefused("Link do płatności nie jest aktywny. Sprawdź status zamówienia."), true);

                return (new CheckoutSessionResponse(provider.Id, provider.Url, provider.ExpiresAt, session.ExpiresAtUtc, session.Id), true);
            }, cancellationToken: timeout.Token);
    }

    // A timeout or 5xx is ambiguous. Only an explicit rejection of the first
    // attempt can release inventory before a provider session ID is known.
    public static async Task RejectFirstAttemptAsync(
        IDbContextFactory<ApplicationDbContext> factory, Guid checkoutId)
    {
        using var timeout = new CancellationTokenSource(StoreTimeout);
        await PostgresSerializationRetry.ExecuteConditionalAsync<bool>(
            factory, async (db, _, ct) =>
            {
                db.EnableSystemCrossTenantAccess();
                var session = await db.CheckoutSessions.SingleAsync(s => s.Id == checkoutId, ct);
                if (session.IsProcessed || session.StripeSessionId is not null ||
                    session.ProviderAttemptAtUtc != session.CreatedAtUtc)
                    return (false, false);
                await ReleaseAsync(db, session, Rejected, DateTime.UtcNow, ct);
                return (true, true);
            }, cancellationToken: timeout.Token);
    }

    public static async Task EndUnpaidAsync(
        IDbContextFactory<ApplicationDbContext> factory, string providerId, string eventType, CancellationToken ct)
    {
        if (eventType is not (Failed or Expired) || string.IsNullOrWhiteSpace(providerId))
            return;

        await PostgresSerializationRetry.ExecuteConditionalAsync<bool>(
            factory, async (db, _, token) =>
            {
                db.EnableSystemCrossTenantAccess();
                var session = await db.CheckoutSessions.SingleOrDefaultAsync(s => s.StripeSessionId == providerId, token);
                if (session is null || session.IsProcessed)
                    return (false, false);
                await ReleaseAsync(db, session, eventType, DateTime.UtcNow, token);
                return (true, true);
            }, cancellationToken: ct);
    }

    private static async Task ReleaseAsync(
        ApplicationDbContext db, CheckoutSession session, string reason, DateTime now, CancellationToken ct)
    {
        session.IsProcessed = true;
        session.FailureReason = reason;
        session.ExpiresAtUtc = now;
        var holds = await db.ReservationHolds.Where(h => h.CheckoutSessionId == session.Id).ToListAsync(ct);
        var cartDeadline = now.AddMinutes(10);
        foreach (var hold in holds)
        {
            hold.CheckoutSessionId = null;
            if (hold.ExpiresAtUtc > cartDeadline)
                hold.ExpiresAtUtc = cartDeadline;
        }
        await db.SaveChangesAsync(ct);
    }
}
