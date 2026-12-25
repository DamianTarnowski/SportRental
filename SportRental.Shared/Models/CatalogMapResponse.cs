namespace SportRental.Shared.Models;

/// <summary>One snapshot of all matching shops, independent of page size or sort order.</summary>
public sealed class CatalogMapResponse
{
    public DateTime StockCheckedAtUtc { get; set; }
    public List<CatalogShopDto> Shops { get; set; } = [];
}

public sealed class CatalogShopDto
{
    public Guid TenantId { get; set; }
    public string TenantName { get; set; } = string.Empty;
    public string? Address { get; set; }
    public string? City { get; set; }
    public string? Voivodeship { get; set; }
    public string? PhoneNumber { get; set; }
    public double? Lat { get; set; }
    public double? Lon { get; set; }
    public int ProductCount { get; set; }
    public int AvailableCount { get; set; }

    /// <summary>
    /// Lowest quote for one available item for the entire selected period,
    /// or the lowest daily rate without a period. Null when nothing can be booked.
    /// </summary>
    public decimal? MinimumPrice { get; set; }
}
