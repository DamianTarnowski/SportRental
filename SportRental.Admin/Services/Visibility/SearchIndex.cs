using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using SportRental.Admin.Data;
using SportRental.Infrastructure.Data;
using SportRental.Shared.Services;

namespace SportRental.Admin.Services.Visibility;

/// <summary>Jedna publiczna strona w mapie witryny. Odcisk zmienia się wtedy, gdy zmienia się jej treść.</summary>
internal sealed record SearchPage(string Path, DateTime ChangedAtUtc, string Fingerprint, bool Announce);

/// <summary>Lista publicznych stron sklepów: jedna dla sitemap.xml i dla zgłoszeń do wyszukiwarek.</summary>
internal static class SearchIndex
{
    private const int Limit = 5000;

    internal static async Task<IReadOnlyList<SearchPage>> ReadAsync(ApplicationDbContext db, CancellationToken ct)
    {
        var shops = await db.Tenants.AsNoTracking().Where(t => !t.IsDemo && t.SearchVisible != false)
            .LeftJoin(db.CompanyInfos.AsNoTracking(), t => t.Id, c => c.TenantId, (t, c) => new
            {
                t.Id, t.Name, t.SearchVisible, t.CreatedAtUtc, t.LogoUrl, t.SaleShippingPrice,
                Company = c == null ? null : new { c.Name, c.Address, c.City, c.PostalCode, c.PhoneNumber, c.Email, c.Description, c.UpdatedAtUtc },
                HoursAtUtc = db.BusinessHoursSchedules.Where(h => h.TenantId == t.Id).Max(h => (DateTime?)h.UpdatedAtUtc)
            })
            .ToListAsync(ct);
        var known = shops.Where(s => !SampleCatalog.IsSample(s.Id)).DistinctBy(s => s.Id).ToDictionary(s => s.Id);
        var ids = known.Keys.ToList();

        var gear = await db.Products.AsNoTracking()
            .Where(p => ids.Contains(p.TenantId) && p.IsActive && !p.Disabled && !p.IsDeleted)
            .OrderByDescending(p => p.CreatedAtUtc).ThenBy(p => p.Id).Take(Limit)
            .Select(p => new { p.Id, p.TenantId, p.Name, p.Description, p.City, ImageUrl = p.ImageUrl != null && p.ImageUrl.StartsWith("data:") ? null : p.ImageUrl, p.DailyPrice, p.HourlyPrice, p.CreatedAtUtc, p.UpdatedAtUtc })
            .ToListAsync(ct);
        var goods = await db.SaleProducts.AsNoTracking()
            .Where(p => ids.Contains(p.TenantId) && p.IsActive && !p.IsDeleted && p.Price > 0m && p.StockQuantity > 0)
            .OrderByDescending(p => p.CreatedAtUtc).ThenBy(p => p.Id).Take(Limit)
            .Select(p => new { p.Id, p.TenantId, p.Name, p.Description, ImageUrl = p.ImageUrl != null && p.ImageUrl.StartsWith("data:") ? null : p.ImageUrl, p.Price, p.CreatedAtUtc, p.UpdatedAtUtc })
            .ToListAsync(ct);

        var pages = new List<SearchPage>();
        foreach (var shop in known.Values.Where(s => s.SearchVisible == true).OrderBy(s => s.Name).ThenBy(s => s.Id))
        {
            var offer = gear.Where(p => p.TenantId == shop.Id).Select(p => $"{p.Name}{p.DailyPrice}")
                .Concat(goods.Where(p => p.TenantId == shop.Id).Select(p => $"{p.Name}{p.Price}")).Order(StringComparer.Ordinal);
            var company = shop.Company;
            pages.Add(new($"/{ShopLink.Path(shop.Id, Sales.SaleCatalog.ShopName(company?.Name, shop.Name),
                    PublicShops.CityOf(company?.City, gear.Where(p => p.TenantId == shop.Id).Select(p => p.City)))}",
                new[] { company?.UpdatedAtUtc, shop.HoursAtUtc }.Max() ?? shop.CreatedAtUtc,
                Print([shop.Name, company?.Name, company?.Address, company?.City, company?.PostalCode, company?.PhoneNumber, company?.Email, company?.Description, shop.LogoUrl, shop.HoursAtUtc?.ToString("O"), .. offer]), true));
        }

        pages.AddRange(gear.Select(p => new SearchPage($"/products/{p.Id:D}", p.UpdatedAtUtc ?? p.CreatedAtUtc,
            Print(p.Name, p.Description, p.ImageUrl, Number(p.DailyPrice), Number(p.HourlyPrice)), known[p.TenantId].SearchVisible == true)));
        pages.AddRange(goods.Select(p => new SearchPage($"/goods/{p.Id:D}", p.UpdatedAtUtc ?? p.CreatedAtUtc,
            Print(p.Name, p.Description, p.ImageUrl, Number(p.Price), Number(known[p.TenantId].SaleShippingPrice)), known[p.TenantId].SearchVisible == true)));
        return pages;
    }

    private static string? Number(decimal? value) => value?.ToString("0.00", CultureInfo.InvariantCulture);

    private static string Print(params string?[] parts) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\u001f', parts))));
}
