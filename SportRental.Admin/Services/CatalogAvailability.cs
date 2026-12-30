using Microsoft.EntityFrameworkCore;
using SportRental.Admin.Services.Guards;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;
using SportRental.Shared.Models;
using SportRental.Shared.Time;

namespace SportRental.Admin.Services;

/// <summary>
/// A point-in-time preview, never a hold. Apply availability before sorting,
/// counting and paging. Only load pricing rules for the final page.
/// </summary>
internal sealed class CatalogAvailability
{
    private readonly RentalPeriod _period;
    private readonly InventoryAvailability _stock;
    private readonly Dictionary<Guid, string> _closed = [];
    private readonly DateOnly _firstDay;
    private ILookup<(Guid Tenant, Guid Product), PriceRule>? _rules;

    private CatalogAvailability(RentalPeriod period, InventoryAvailability stock, DateTime asOfUtc)
    {
        _period = period;
        _stock = stock;
        AsOfUtc = asOfUtc;
        _firstDay = DateOnly.FromDateTime(period.PickupLocal);
    }

    public DateTime AsOfUtc { get; }
    public Guid[] ClosedTenants => [.. _closed.Keys];
    public Guid[] FullyBookedProducts => [.. _stock.FullyBooked];
    public bool NoUnitsLeft(Guid tenant, Guid product) =>
        !_closed.ContainsKey(tenant) && _stock.FullyBooked.Contains(product);

    /// <summary>
    /// Products come directly from the filtered public catalog query (already scoped to active,
    /// non-demo, bookable listings), avoiding a redundant Products self-join on matching IDs.
    /// </summary>
    public static async Task<CatalogAvailability> LoadAsync(
        ApplicationDbContext db, IQueryable<InventoryAvailability.ProductCapacity> availableProducts,
        RentalPeriod period, CancellationToken ct)
    {
        var tenants = await availableProducts.Select(p => p.TenantId).Distinct().ToArrayAsync(ct);
        return await ReadAsync(db, availableProducts, tenants, period, DateTime.UtcNow, ct);
    }

    /// <summary>Identifiers come from the public query in this repeatable-read transaction.</summary>
    internal static Task<CatalogAvailability> ForSelectedAsync(
        ApplicationDbContext db, Guid[] productIds, Guid[] tenants, RentalPeriod period, CancellationToken ct)
    {
        // A stock read uses the same keys in both arms of UNION ALL.
        // Expose them as rows for the join instead of scanning the array
        // once per hold and rental item.
        var selection = db.Database.SqlQuery<Guid>($"SELECT unnest({productIds}) AS \"Value\"");
        var products = db.Products.AsNoTracking()
            .Where(p => p.Available && p.AvailableQuantity > 0 && selection.Contains(p.Id));
        return ReadAsync(db, products, tenants, period, DateTime.UtcNow, ct);
    }

    /// <summary>Rows were selected from the public catalog in the same database snapshot.</summary>
    public static Task<CatalogAvailability> ForBatchAsync(
        ApplicationDbContext db, IReadOnlyList<ProductDto> rows, RentalPeriod period, DateTime asOfUtc, CancellationToken ct)
    {
        var ids = rows.Select(p => p.Id).ToArray();
        var tenants = rows.Select(p => p.TenantId).Distinct().ToArray();
        var products = db.Products.AsNoTracking().Where(p => ids.Contains(p.Id));
        return ReadAsync(db, products, tenants, period, asOfUtc, ct);
    }

    private static Task<CatalogAvailability> ReadAsync(
        ApplicationDbContext db, IQueryable<Product> products, Guid[] tenants, RentalPeriod period,
        DateTime asOfUtc, CancellationToken ct) =>
        ReadAsync(
            db,
            products.Select(p => new InventoryAvailability.ProductCapacity
            {
                TenantId = p.TenantId,
                Id = p.Id,
                AvailableQuantity = p.AvailableQuantity
            }),
            tenants, period, asOfUtc, ct);

    private static async Task<CatalogAvailability> ReadAsync(
        ApplicationDbContext db, IQueryable<InventoryAvailability.ProductCapacity> products, Guid[] tenants,
        RentalPeriod period, DateTime asOfUtc, CancellationToken ct)
    {
        if (tenants.Length == 0)
            return new CatalogAvailability(period, new InventoryAvailability(), asOfUtc);

        var calendar = await ShopCalendar.LoadAsync(db, tenants, period.StartUtc, period.EndUtc, ct);
        var stock = await InventoryAvailability.ReadAsync(
            db, products, period.StartUtc, period.EndUtc, asOfUtc, ct);
        var result = new CatalogAvailability(period, stock, asOfUtc);
        foreach (var tenant in tenants)
        {
            if (calendar.ClosedReason(tenant, period.StartUtc, period.EndUtc) is { } reason)
                result._closed.Add(tenant, reason);
        }
        return result;
    }

    public async Task LoadRatesAsync(ApplicationDbContext db, Guid[] productIds, CancellationToken ct)
    {
        if (productIds.Length == 0)
            return;

        var rules = await ActiveRates(db).Where(r => productIds.Contains(r.ProductId)).ToListAsync(ct);
        _rules = rules.ToLookup(r => (r.TenantId, r.ProductId));
    }

    internal IQueryable<PriceRule> ActiveRates(ApplicationDbContext db)
    {
        var lastDay = _firstDay.AddDays(_period.Days - 1);
        return db.PriceRules.AsNoTracking()
            .Where(r => r.IsActive && r.FromDate <= lastDay && r.ToDate >= _firstDay);
    }

    internal decimal UnitTotal(decimal dailyPrice, IEnumerable<PriceRule> rules) =>
        PriceCalculator.CalculateDailySubtotal(dailyPrice, 1, _firstDay, _period.Days, rules);

    public int Free(Guid product, int capacity, bool available) =>
        available ? _stock.Free(product, capacity) : 0;

    public string? Reason(Guid tenant, Guid product, bool listed) =>
        !listed ? "Sprzęt jest niedostępny." :
        _closed.TryGetValue(tenant, out var reason) ? reason :
        _stock.FullyBooked.Contains(product) ? "Brak wolnych sztuk w tym terminie." : null;

    public decimal Price(Guid tenant, Guid product, decimal dailyPrice) =>
        UnitTotal(dailyPrice, _rules?[(tenant, product)] ?? []);
}
