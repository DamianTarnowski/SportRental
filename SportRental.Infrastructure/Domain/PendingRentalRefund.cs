namespace SportRental.Infrastructure.Domain;

/// <summary>
/// A durable, per-booking refund reservation. Acknowledgements for an older
/// attempt cannot settle a newer one. A known provider reference enables
/// read-only status checks instead of another refund request.
/// </summary>
public sealed record PendingRentalRefund(
    Guid AttemptId,
    string Key,
    decimal Amount,
    string PaymentId,
    DateTime StartedAtUtc,
    DateTime AttemptedAtUtc,
    string? ProviderReference = null);
