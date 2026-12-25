using Microsoft.EntityFrameworkCore;
using SportRental.Admin.Services;
using SportRental.Infrastructure.Data;
using SportRental.Shared.Models;

namespace SportRental.Admin.Api;

public static partial class Endpoints
{
    // Keep the original API aliases. Quantity is the physical count, whereas
    // AvailableQuantity represents free units in the requested time window.
    private sealed class Listing : ProductDto
    {
        public decimal PricePerDay => DailyPrice;
        public int Quantity { get; init; }
    }

    private static IQueryable<Listing> PublicListings(ApplicationDbContext db, Guid? shopId)
    {
        var products = db.Products.IgnoreQueryFilters().AsNoTracking()
            .Where(p => p.IsActive && !p.Disabled && !p.IsDeleted);
        if (shopId is { } shop)
            products = products.Where(p => p.TenantId == shop);

        return products
            .Join(db.Tenants.Where(t => !t.IsDemo), p => p.TenantId, t => t.Id, (p, t) => new { Product = p, t.Name })
            .LeftJoin(db.CompanyInfos, row => row.Product.TenantId, c => c.TenantId,
                (row, info) => new Listing
                {
                    Id = row.Product.Id,
                    TenantId = row.Product.TenantId,
                    TenantName = row.Name,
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
                    City = row.Product.City ?? (info == null ? null : info.City),
                    Voivodeship = row.Product.Voivodeship ?? (info == null ? null : info.Voivodeship),
                    Lat = info == null ? null : info.Lat,
                    Lon = info == null ? null : info.Lon
                });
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
        if (hours.HasValue && row.HourlyPrice is not > 0m)
            row.AvailabilityMessage = "Ten sprzęt można wypożyczyć tylko na dni.";

        row.IsAvailable = row.AvailabilityMessage is null;
        row.AvailableQuantity = preview.Free(row.Id, row.Quantity, row.IsAvailable);
        if (row.IsAvailable)
        {
            row.PeriodPrice = hours is int count
                ? Math.Round(row.HourlyPrice!.Value * count, 2, MidpointRounding.AwayFromZero)
                : preview.Price(row.TenantId, row.Id, row.DailyPrice);
        }
        return row;
    }

    // Same-shop equipment can be collected together. For a different shop,
    // offer only the same category in the same city when a city is known.
    private static IQueryable<Listing> Alternatives(IQueryable<Listing> listings, Listing source, bool hourly)
    {
        var category = LegacyPublicTextNormalizer.GetFilterCandidates(
            CatalogCategory.FilterName(source.Category) ?? "");
        var plural = CatalogCategory.PluralAlias(category.Canonical);
        var city = LegacyPublicTextNormalizer.GetFilterCandidates(source.City ?? "");
        var sourcePrice = hourly ? source.HourlyPrice ?? 0m : source.DailyPrice;

        return listings.Where(p => p.Id != source.Id && p.IsAvailable && (!hourly || p.HourlyPrice > 0m))
            .Select(p => new
            {
                Item = p,
                SameShop = p.TenantId == source.TenantId,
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
