using System.Data;
using System.Globalization;
using Microsoft.EntityFrameworkCore;
using SportRental.Admin.Services;
using SportRental.Infrastructure.Data;
using SportRental.Shared.Models;
using SportRental.Shared.Time;

namespace SportRental.Admin.Api;

public static partial class Endpoints
{
    private static readonly StringComparer ShopNames =
        StringComparer.Create(CultureInfo.GetCultureInfo("pl-PL"), ignoreCase: true);

    internal static async Task<IResult> GetCatalogMapResultAsync(
        HttpRequest request, IDbContextFactory<ApplicationDbContext> dbFactory, CatalogFilters filters,
        string? pickup = null, string? returnAt = null, CancellationToken ct = default)
    {
        var window = ReadCatalogPeriod(pickup, returnAt);
        if (window is RentalPeriodError invalid)
            return Results.BadRequest(new { error = invalid.Message });

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        db.EnableSystemCrossTenantAccess();
        await using var snapshot = window is RentalPeriod && db.Database.IsRelational()
            ? await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct) : null;

        var (_, matches, preview) = await SelectCatalogAsync(request, db, filters, window, ct);
        // Group the whole filtered catalog in SQL. A shop without coordinates
        // still has a public offer and belongs in the list next to the map.
        var groups = matches.GroupBy(row => new { row.Product.TenantId, row.Product.TenantName })
            .Select(g => new
            {
                g.Key.TenantId,
                g.Key.TenantName,
                ProductCount = g.Count(),
                AvailableCount = g.Count(row => row.IsAvailable),
                Minimum = g.Min(row => row.IsAvailable ? (decimal?)row.Product.DailyPrice : null)
            });

        var shops = await groups.LeftJoin(db.CompanyInfos.AsNoTracking(),
            g => g.TenantId, info => info.TenantId, (g, info) => new CatalogShopDto
            {
                TenantId = g.TenantId,
                TenantName = g.TenantName ?? string.Empty,
                Address = info == null ? null : info.Address,
                City = info == null ? null : info.City,
                Voivodeship = info == null ? null : info.Voivodeship,
                PhoneNumber = info == null ? null : info.PhoneNumber,
                Lat = info == null ? null : info.Lat,
                Lon = info == null ? null : info.Lon,
                ProductCount = g.ProductCount,
                AvailableCount = g.AvailableCount,
                MinimumPrice = g.Minimum
            }).ToListAsync(ct);
        if (preview is not null && shops.Any(s => s.AvailableCount > 0))
            await PriceShopsAsync(db, preview, matches.Where(row => row.IsAvailable).Select(row => row.Product), shops, ct);

        if (snapshot is not null)
            await snapshot.CommitAsync(ct);

        foreach (var shop in shops)
        {
            shop.TenantName = LegacyPublicTextNormalizer.Normalize(shop.TenantName) ?? shop.TenantName;
            shop.Address = LegacyPublicTextNormalizer.Normalize(shop.Address);
            shop.City = LegacyPublicTextNormalizer.Normalize(shop.City);
            shop.Voivodeship = LegacyPublicTextNormalizer.Normalize(shop.Voivodeship);
        }
        return Results.Ok(new CatalogMapResponse
        {
            StockCheckedAtUtc = preview?.AsOfUtc ?? DateTime.UtcNow,
            Shops = [.. shops.OrderBy(s => s.TenantName, ShopNames).ThenBy(s => s.TenantId)]
        });
    }

    private static async Task PriceShopsAsync(
        ApplicationDbContext db, CatalogAvailability preview, IQueryable<Listing> available,
        List<CatalogShopDto> shops, CancellationToken ct)
    {
        var rates = preview.ActiveRates(db);
        Dictionary<Guid, decimal> seasonal = [];
        await foreach (var (tenant, price) in SeasonalAmountsAsync(preview, available, rates, ct))
        {
            if (!seasonal.TryGetValue(tenant, out var previous) || price.Amount < previous)
                seasonal[tenant] = price.Amount;
        }

        // A seasonal surcharge can affect the product with the lowest base
        // rate. In those shops compare the cheapest seasonal quote only with
        // products that have no rules in the requested period.
        var affected = seasonal.Keys.ToArray();
        var regular = affected.Length == 0 ? [] :
            await WithoutSeasonalPrices(available.Where(p => affected.Contains(p.TenantId)), rates)
                .GroupBy(p => p.TenantId)
                .Select(g => new { TenantId = g.Key, Daily = g.Min(p => p.DailyPrice) })
                .ToDictionaryAsync(row => row.TenantId, row => row.Daily, ct);

        foreach (var shop in shops)
        {
            if (shop.MinimumPrice is not { } daily) continue;
            shop.MinimumPrice = seasonal.TryGetValue(shop.TenantId, out var amount)
                ? regular.TryGetValue(shop.TenantId, out var ordinary)
                    ? Math.Min(amount, preview.UnitTotal(ordinary, []))
                    : amount
                : preview.UnitTotal(daily, []);
        }
    }
}
