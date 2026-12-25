namespace SportRental.Shared.Models;

/// <summary>All lines are for one shop. At least one line replaces a current hold.</summary>
public sealed record RebookHoldsRequest(
    DateTime StartDateUtc, DateTime EndDateUtc, RentalTypeDto RentalType,
    string SessionId, RebookLine[] Items)
{
    public Guid OperationId { get; init; } = Guid.NewGuid();
}

public sealed record RebookLine(Guid ProductId, int Quantity, Guid? PreviousHoldId);
public sealed record RebookedLine(Guid ProductId, Guid HoldId);
public sealed record RebookedHolds(DateTime ExpiresAtUtc, RebookedLine[] Items);
public sealed record ReservationRefused(string Message);
public union RebookingResult(RebookedHolds, ReservationRefused);

/// <summary>A declined edit preserves an existing reservation. A new line may be saved without a hold.</summary>
public sealed record CartUpdated;
public sealed record CartLineWithoutHold(string Reason);
public sealed record CartNotPersisted(string Reason);
public union CartUpdateResult(CartUpdated, CartLineWithoutHold, CartNotPersisted, ReservationRefused)
{
    public string? Problem => this switch
    {
        CartUpdated => null,
        CartLineWithoutHold line => line.Reason,
        CartNotPersisted local => local.Reason,
        ReservationRefused refusal => refusal.Message,
        null => "Nie udało się potwierdzić zmiany koszyka."
    };
}
