using System.ComponentModel.DataAnnotations;

namespace SportRental.Infrastructure.Domain;

/// <summary>
/// Towar na sprzedaż, np. wosk narciarski. W odróżnieniu od <see cref="Product"/> nie wraca po terminie,
/// dlatego ma stan magazynowy zamiast kalendarza dostępności.
/// </summary>
public class SaleProduct
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }

    [Required, MaxLength(200)]
    public string Name { get; set; } = string.Empty;

    [MaxLength(100)]
    public string? Category { get; set; }

    [MaxLength(100)]
    public string? Producer { get; set; }

    [MaxLength(5000)]
    public string? Description { get; set; }

    public string? ImageUrl { get; set; }
    public string? ImageBasePath { get; set; }
    public int[]? ImageVariantWidths { get; set; }

    /// <summary>Cena brutto za sztukę.</summary>
    public decimal Price { get; set; }

    /// <summary>Sztuki, które można jeszcze sprzedać. Zmienia je zapłacone zamówienie, zwrot i ręczna korekta.</summary>
    public int StockQuantity { get; set; }

    /// <summary>Ukryty towar widzi tylko obsługa.</summary>
    public bool IsActive { get; set; }

    /// <summary>Usunięty z oferty. Zostaje w bazie ze względu na stare zamówienia.</summary>
    public bool IsDeleted { get; set; }

    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime? UpdatedAtUtc { get; set; }
}
