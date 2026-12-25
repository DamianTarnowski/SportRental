namespace SportRental.Infrastructure.Domain;

/// <summary>One separate counter payment for the part of damage not covered by the deposit.</summary>
public sealed record DamageReceipt
{
    public required Guid Id { get; init; }
    public required decimal Amount { get; init; }
    public required string Method { get; init; }
    public required DateTime PaidAtUtc { get; init; }
}
