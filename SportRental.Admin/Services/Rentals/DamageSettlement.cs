using Microsoft.EntityFrameworkCore;
using SportRental.Admin.Services.Guards;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;
using SportRental.Shared.Formatting;

namespace SportRental.Admin.Services.Rentals;

/// <summary>The charge, applied deposit and any distinct payment shown at the counter.</summary>
public sealed record DamageBalance(
    Guid TenantId, Guid RentalId, decimal Charge, decimal CoveredByDeposit, decimal Due, DamageReceipt? Receipt)
{
    internal static DamageBalance? Capture(Rental rental)
    {
        if (rental.DamageCharge is not > 0m)
            return null;

        var charge = rental.DamageCharge.Value;
        var due = RentalCredit.DamageDue(rental);
        var covered = Math.Max(0m, charge - due - (rental.DamagePayment?.Amount ?? 0m));
        return new DamageBalance(rental.TenantId, rental.Id, charge, covered, due, rental.DamagePayment);
    }
}

internal closed record class DamageAction
{
    internal sealed record Collect(string Method) : DamageAction;
    internal sealed record Reverse(Guid ReceiptId) : DamageAction;
}

/// <summary>
/// A manual receipt never changes the rental price, its invoice, the online
/// deposit or the fee collection date. Receipt and audit entry commit together.
/// </summary>
internal static class DamageSettlement
{
    internal const string Changed = "Rozliczenie szkody zmieniło się. Sprawdź bieżące saldo przed kolejną operacją.";

    internal static Task<CounterPaymentResult> ApplyAsync(
        IDbContextFactory<ApplicationDbContext> factory, Guid tenantId, DamageBalance expected,
        DamageAction action, DateTime nowUtc, Guid? actorId, string? actorName, CancellationToken ct = default)
    {
        if (tenantId == Guid.Empty || expected.TenantId != tenantId)
            return Task.FromResult<CounterPaymentResult>(new PaymentNotRecorded(Changed));

        return PostgresSerializationRetry.ExecuteConditionalAsync<CounterPaymentResult>(
            factory, async (db, postgres, token) =>
            {
                var rental = postgres
                    ? await db.Rentals.FromSqlInterpolated(
                            $"SELECT * FROM \"Rentals\" WHERE \"Id\" = {expected.RentalId} AND \"TenantId\" = {tenantId} FOR UPDATE")
                        .SingleOrDefaultAsync(token)
                    : await db.Rentals.SingleOrDefaultAsync(r => r.Id == expected.RentalId && r.TenantId == tenantId, token);
                if (rental is not { Status: RentalStatus.Completed } || DamageBalance.Capture(rental) != expected)
                    return (new PaymentNotRecorded(Changed), false);
                if (rental.PendingRefund is not null)
                    return (new PaymentNotRecorded(RentalRefunds.InProgress), false);

                DamageReceipt receipt;
                switch (action)
                {
                    case DamageAction.Collect collect:
                        if (rental.DamagePayment is not null || expected.Due <= 0m ||
                            expected.Due != decimal.Round(expected.Due, 2) ||
                            collect.Method is not ("Cash" or "Card" or "Transfer" or "BLIK" or "Other"))
                            return (new PaymentNotRecorded(Changed), false);
                        receipt = new DamageReceipt
                        {
                            Id = Guid.NewGuid(), Amount = expected.Due, Method = collect.Method, PaidAtUtc = nowUtc
                        };
                        rental.DamagePayment = receipt;
                        break;
                    case DamageAction.Reverse reverse:
                        if (rental.DamagePayment is not { } current || current.Id != reverse.ReceiptId)
                            return (new PaymentNotRecorded(Changed), false);
                        receipt = current;
                        rental.DamagePayment = null;
                        break;
                }

                var recorded = action is DamageAction.Collect;
                var description = recorded ? "Zapisano wpłatę za szkodę" : "Cofnięto wpłatę za szkodę";
                db.AuditLogs.Add(new AuditLog
                {
                    Id = Guid.NewGuid(), TenantId = tenantId, Date = nowUtc, UserId = actorName, UserGuid = actorId,
                    Action = recorded ? "DamagePaymentRecorded" : "DamagePaymentReversed",
                    EntityId = rental.Id, EntityType = nameof(Rental),
                    Message = $"{description} {receipt.Amount.Pln()} ({receipt.Method}). Numer wpłaty {receipt.Id:N}."
                });
                await db.SaveChangesAsync(token);
                return (new PaymentRecorded(nowUtc), true);
            }, tenantId, cancellationToken: ct);
    }
}
