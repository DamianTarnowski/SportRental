using Microsoft.EntityFrameworkCore;
using SportRental.Admin.Services;
using SportRental.Infrastructure.Data;
using SportRental.Shared.Models;
using SportRental.Shared.Time;

namespace SportRental.Admin.Api;

public static partial class Endpoints
{
    // Keep the original API aliases. Quantity is the physical count, whereas
    // AvailableQuantity represents free units in the requested time window.
    private sealed class Listing : ProductDto
    {
        public decimal PricePerDay => DailyPrice;
        public int Quantity { get; init; }

        // Accept old name-based search links even after the public trading name changes.
        [System.Text.Json.Serialization.JsonIgnore]
        public string RegisteredName { get; init; } = string.Empty;
    }

    private static IQueryable<Listing> PublicListings(ApplicationDbContext db, Guid? shopId, bool listedOnly = false)
    {
        var products = db.Products.IgnoreQueryFilters().AsNoTracking()
            .Where(p => p.IsActive && !p.Disabled && !p.IsDeleted);
        if (shopId is { } shop)
            products = products.Where(p => p.TenantId == shop);

        return products
            .Join(db.Tenants.Where(t => !t.IsDemo && (!listedOnly || t.SearchVisible == true)), p => p.TenantId, t => t.Id, (p, t) => new { Product = p, t.Name })
            .LeftJoin(db.CompanyInfos, row => row.Product.TenantId, c => c.TenantId,
                (row, info) => new Listing
                {
                    Id = row.Product.Id,
                    TenantId = row.Product.TenantId,
                    RegisteredName = row.Name,
                    TenantName = info == null || string.IsNullOrWhiteSpace(info.Name) ? row.Name : info.Name.Trim(),
                    Name = row.Product.Name,
                    Sku = row.Product.Sku,
                    Category = row.Product.Category,
                    Description = row.Product.Description,
                    ImageUrl = row.Product.ImageUrl,
                    ImageBasePath = row.Product.ImageBasePath,
                    ImageVariantWidths = row.Product.ImageVariantWidths,
                    HasOriginalImage = row.Product.HasOriginalImage,
                    DailyPrice = row.Product.DailyPrice,
                    HourlyPrice = row.Product.HourlyPrice,
                    Quantity = row.Product.AvailableQuantity,
                    AvailableQuantity = row.Product.AvailableQuantity,
                    IsAvailable = row.Product.Available && row.Product.AvailableQuantity > 0,
                    PickupAddress = info == null ? null : info.Address,
                    City = !string.IsNullOrWhiteSpace(row.Product.City) ? row.Product.City.Trim()
                        : info == null || info.City == null ? null : info.City.Trim(),
                    Voivodeship = !string.IsNullOrWhiteSpace(row.Product.Voivodeship) ? row.Product.Voivodeship.Trim()
                        : info == null || info.Voivodeship == null ? null : info.Voivodeship.Trim(),
                    Lat = info == null ? null : info.Lat,
                    Lon = info == null ? null : info.Lon
                });
    }

    internal static async Task<IResult> GetCartProductsAsync(
        HttpRequest request, IDbContextFactory<ApplicationDbContext> factory, string? ids, CancellationToken ct)
    {
        var values = ids?.Split(',', CheckoutLimits.Products + 1, StringSplitOptions.TrimEntries);
        if (values is not { Length: > 0 and <= CheckoutLimits.Products })
            return Results.BadRequest(new { error = $"Podaj od 1 do {CheckoutLimits.Products} identyfikatorów produktów." });

        var selected = new Guid[values.Length];
        for (var index = 0; index < values.Length; index++)
        {
            if (!Guid.TryParse(values[index], out var productId) || productId == Guid.Empty)
                return Results.BadRequest(new { error = "Nieprawidłowy identyfikator produktu." });
            selected[index] = productId;
        }

        await using var db = await factory.CreateDbContextAsync(ct);
        db.EnableSystemCrossTenantAccess();
        // This read checks whether a listing is still valid. Its physical capacity
        // must not be reduced by the customer's own cart holds a second time.
        var products = await PublicListings(db, ResolvePublicCatalogTenantId(request))
            .Where(p => selected.Contains(p.Id))
            .Select(p => new CartProduct(p.Id, p.TenantId, p.IsAvailable, p.AvailableQuantity, p.HourlyPrice > 0m,
                p.TenantName, p.PickupAddress, p.City)).ToListAsync(ct);
        return Results.Ok(products.Select(p => p with
        {
            TenantName = LegacyPublicTextNormalizer.Normalize(p.TenantName),
            PickupAddress = LegacyPublicTextNormalizer.Normalize(p.PickupAddress),
            City = LegacyPublicTextNormalizer.Normalize(p.City)
        }).ToArray());
    }

    private static Listing Present(Listing row, HttpRequest request, CatalogAvailability? preview, int? hours = null)
    {
        row.TenantName = LegacyPublicTextNormalizer.Normalize(row.TenantName);
        row.Name = LegacyPublicTextNormalizer.Normalize(row.Name) ?? row.Name;
        row.Category = LegacyPublicTextNormalizer.Normalize(row.Category);
        row.Description = LegacyPublicTextNormalizer.Normalize(row.Description);
        row.ImageUrl = ToAbsoluteUrl(row.ImageUrl, request);
        row.PickupAddress = LegacyPublicTextNormalizer.Normalize(row.PickupAddress);
        row.City = LegacyPublicTextNormalizer.Normalize(row.City);
        row.Voivodeship = LegacyPublicTextNormalizer.Normalize(row.Voivodeship);
        if (preview is null)
            return row;

        row.AvailabilityMessage = preview.Reason(row.TenantId, row.Id, row.IsAvailable);
        row.FullyBooked = row.IsAvailable && (!hours.HasValue || row.HourlyPrice is > 0m)
            && preview.NoUnitsLeft(row.TenantId, row.Id);
        if (hours.HasValue && row.HourlyPrice is not > 0m)
            row.AvailabilityMessage = "Ten sprzęt można wypożyczyć tylko na dni.";

        row.AvailableQuantity = preview.Free(row.Id, row.Quantity, row.AvailabilityMessage is null);
        if (row.AvailableQuantity <= 0)
            row.AvailabilityMessage ??= "Brak wolnych sztuk w tym terminie.";
        row.IsAvailable = row.AvailabilityMessage is null;
        if (row.IsAvailable)
        {
            row.PeriodPrice = hours is int count
                ? PriceCalculator.HourlySubtotal(row.HourlyPrice!.Value, count)
                : row.PeriodPrice ?? preview.Price(row.TenantId, row.Id, row.DailyPrice);
        }
        return row;
    }

    private static async Task PresentDetailsAsync(ApplicationDbContext db, HttpRequest request,
        Listing product, IQueryable<Listing>? candidates, RentalPeriod period, bool hourly, CancellationToken ct)
    {
        // The ordered query is never embedded in the stock/hold joins. Bound the
        // working set and widen it only if the early choices are unavailable.
        const int limit = 4;
        var canSuggestAnotherDay = candidates is not null && product.IsAvailable && product.Quantity > 0;
        var compareRates = period.FitsHourSelector() && product.HourlyPrice is > 0m;
        var count = 24;
        var offset = 0;
        var asOfUtc = DateTime.UtcNow;
        product.StockCheckedAtUtc = asOfUtc;
        int? hours = hourly ? period.Hours : null;
        List<ProductDto> related = [];
        while (true)
        {
            List<Listing> batch = candidates is null ? [] :
                await candidates.Skip(offset).Take(count).ToListAsync(ct);
            if (offset > 0 && batch.Count == 0)
                break;

            var preview = await CatalogAvailability.ForBatchAsync(db,
                offset == 0 ? [product, .. batch] : batch, period, asOfUtc, ct);
            var matches = batch
                .Where(p => preview.Reason(p.TenantId, p.Id, p.IsAvailable) is null)
                .Take(limit - related.Count)
                .ToArray();

            if (!hourly)
            {
                var ids = matches.Select(p => p.Id);
                await preview.LoadRatesAsync(db, offset == 0 ? [product.Id, .. ids] : [.. ids], ct);
            }
            if (offset == 0)
            {
                Present(product, request, preview, hours);
                if (compareRates && product.PeriodPrice is decimal quoted)
                {
                    if (hourly)
                        await preview.LoadRatesAsync(db, [product.Id], ct);
                    var other = hourly ? preview.Price(product.TenantId, product.Id, product.DailyPrice)
                        : PriceCalculator.HourlySubtotal(product.HourlyPrice!.Value, period.Hours);
                    if (other > 0m && other < quoted)
                        product.CheaperRate = new LowerRentalRate(
                            hourly ? RentalTypeDto.Daily : RentalTypeDto.Hourly, other, quoted - other);
                }
            }
            foreach (var match in matches)
            {
                if (Present(match, request, preview, hours).IsAvailable)
                    related.Add(match);
            }

            if (related.Count == limit || batch.Count < count)
                break;
            offset += count;
            count = Math.Min(192, count * 2);
        }

        if (candidates is not null)
            product.Alternatives = related;
        if (canSuggestAnotherDay && !product.IsAvailable)
            product.NextAvailable = await NextRentalWindow.FindAsync(
                db, product, product.Quantity, period, hourly, asOfUtc, ct);
    }

    // Same-shop equipment can be collected together. For a different shop,
    // offer only the same category in the same city when a city is known.
    private static IQueryable<Listing> Alternatives(IQueryable<Listing> listings, Listing source, bool hourly)
    {
        var category = LegacyPublicTextNormalizer.GetFilterCandidates(
            CatalogCategory.FilterName(source.Category) ?? "");
        var plural = CatalogCategory.PluralAlias(category.Canonical);
        var city = LegacyPublicTextNormalizer.GetFilterCandidates(source.City ?? "");
        var tenantId = source.TenantId;
        var sourceId = source.Id;
        var sourcePrice = hourly ? source.HourlyPrice ?? 0m : source.DailyPrice;

        return listings.Where(p => p.Id != sourceId && p.IsAvailable && (!hourly || p.HourlyPrice > 0m))
            .Select(p => new
            {
                Item = p,
                SameShop = p.TenantId == tenantId,
                SameCategory = category.Canonical != "" && p.Category != null &&
                    (p.Category.Trim().ToLower() == category.Canonical ||
                     p.Category.Trim().ToLower() == category.Legacy ||
                     (plural != null && p.Category.Trim().ToLower() == plural)),
                SameCity = city.Canonical == "" || (p.City != null &&
                    (p.City.Trim().ToLower() == city.Canonical || p.City.Trim().ToLower() == city.Legacy)),
                Price = hourly ? p.HourlyPrice ?? 0m : p.DailyPrice
            })
            .Where(x => x.SameShop || (x.SameCategory && x.SameCity))
            .OrderByDescending(x => x.SameCategory)
            .ThenByDescending(x => x.SameShop)
            .ThenBy(x => Math.Abs(x.Price - sourcePrice))
            .ThenBy(x => x.Item.Name)
            .ThenBy(x => x.Item.Id)
            .Select(x => x.Item);
    }
}
