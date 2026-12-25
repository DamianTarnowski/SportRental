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
    PendingReturnDetails? Equipment = null)
{
    public string ProviderKey() => $"{Key}:{OperationId:N}";
}

/// <summary>Original counter decisions required to resume the same equipment return after a restart.</summary>
public sealed record PendingReturnDetails(
    string Condition,
    string? Notes,
    decimal? DamageCharge,
    int TimelinessScore,
    int ConditionScore,
    int CommunicationScore,
    bool RateCustomer);
