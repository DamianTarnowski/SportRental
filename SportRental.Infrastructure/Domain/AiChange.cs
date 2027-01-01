using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;

namespace SportRental.Infrastructure.Domain;

/// <summary>
/// Zmiana, którą zapisał asystent. Trzyma tyle, żeby cofnąć ją jednym kliknięciem.
/// <see cref="AuditLog"/> jest dziennikiem do czytania i tej roli nie pełni.
/// </summary>
public class AiChange
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public DateTime AtUtc { get; set; }
    public Guid? ActorUserId { get; set; }
    [MaxLength(256)]
    public string? ActorName { get; set; }

    [Required, MaxLength(500)]
    public string Summary { get; set; } = string.Empty;

    public List<AiChangeStep> Steps { get; set; } = [];
    public DateTime? UndoneAtUtc { get; set; }
}

[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(CustomerNotesStep), "customer-notes")]
[JsonDerivedType(typeof(GoodsStep), "goods")]
[JsonDerivedType(typeof(GearTextStep), "gear-text")]
public abstract record AiChangeStep;

public sealed record CustomerNotesStep(Guid CustomerId, string? Before, string? After) : AiChangeStep;

/// <summary>Opis sprzętu do wypożyczenia.</summary>
public sealed record GearTextStep(Guid ProductId, string? Before, string? After) : AiChangeStep;

/// <summary>Stan zapisujemy jako różnicę, bo między zmianą a cofnięciem towar może się sprzedać.</summary>
public sealed record GoodsStep(
    Guid ProductId, bool Created, int StockDelta, decimal PriceBefore, decimal PriceAfter, bool ActiveBefore, bool ActiveAfter) : AiChangeStep;
