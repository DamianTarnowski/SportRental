using Microsoft.EntityFrameworkCore;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;

namespace SportRental.Admin.Services.Rentals;

public sealed partial class RentalLifecycleService
{
    /// <summary>
    /// Resume the exact action that created this ticket. Read the stored terms
    /// on the server and recheck the attempt when taking the reservation.
    /// </summary>
    public async Task<RentalOperationResult> ResumeRefundAsync(ResumeRefundCommand command, CancellationToken ct = default)
    {
        Rental? rental;
        RefundQuote quote;
        await using (var db = await _dbFactory.CreateTenantDbContextAsync(command.TenantId, ct))
        {
            rental = await db.Rentals.AsNoTracking().SingleOrDefaultAsync(r => r.Id == command.RentalId, ct);
            if (rental is null)
                return RentalOperationResult.Fail(RentalOperationErrorKind.NotFound, "Nie znaleziono wypożyczenia.");
            quote = await RefundQuote.ReadAsync(db, rental, ct);
        }

        if (rental.PendingRefund is not { } claim || claim.AttemptId != command.AttemptId)
            return new RefundBlocked(RefundQuote.Changed).For(rental);

        if (claim.Key == RentalRefunds.CancellationKey(rental.Id))
        {
            return await CancelRentalAsync(new RentalCancelCommand(
                rental.Id, null, true, false, command.TenantId, command.ActorUserId, command.ActorName, claim.AttemptId), ct);
        }
        if (claim.Key == RentalRefunds.ReturnKey(rental.Id) && claim.Equipment is { } details)
        {
            return await ReturnRentalAsync(new RentalReturnCommand(
                command.TenantId, rental.Id, details.Condition, details.Notes, claim.Amount, details.DamageCharge,
                details.TimelinessScore, details.ConditionScore, details.CommunicationScore, details.RateCustomer,
                ActorUserId: command.ActorUserId, ActorName: command.ActorName, ExpectedAttempt: claim.AttemptId), ct);
        }

        var requested = claim.Key == RefundQuote.ProviderKey(rental.Id, quote.DepositTarget)
            ? quote.DepositTarget : quote.Target;
        if (!requested.Online || claim.Key != RefundQuote.ProviderKey(rental.Id, requested) || claim.Amount != requested.Amount)
            return new RefundBlocked(RefundQuote.Changed).For(rental);

        return await RefundPaymentAsync(new RentalRefundPaymentCommand(command.TenantId, rental.Id,
            command.ActorUserId, command.ActorName, quote, requested, claim.AttemptId), ct);
    }
}
