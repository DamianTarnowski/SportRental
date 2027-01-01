namespace SportRental.Infrastructure.Domain;

/// <summary>
/// A durable, per-booking refund reservation. Acknowledgements for an older
/// attempt cannot settle a newer one. OperationId spans all retries until
/// the provider definitively accepts or rejects this particular transfer.
/// </summary>
public sealed record PendingRentalRefund(
    Guid AttemptId,
    Guid OperationId,
    string Key,
    decimal Amount,
    string PaymentId,
    DateTime StartedAtUtc,
    DateTime AttemptedAtUtc,
    string? ProviderReference = null,
    PendingReturnDetails? Equipment = null,
    CancellationNote? Cancellation = null)
{
    public string ProviderKey() => $"{Key}:{OperationId:N}";
}

/// <summary>Kto odwołał rezerwację i dlaczego. Zostaje przy zwrocie, bo dokończyć go może ktoś inny, a klient i sklep mają dostać prawdziwą wiadomość.</summary>
public sealed record CancellationNote(bool ByShop, string? Reason);

/// <summary>Original counter decisions required to resume the same equipment return after a restart.</summary>
public sealed record PendingReturnDetails(
    string Condition,
    string? Notes,
    decimal? DamageCharge,
    int TimelinessScore,
    int ConditionScore,
    int CommunicationScore,
    bool RateCustomer);
