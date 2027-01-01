using Microsoft.EntityFrameworkCore;
using SportRental.Admin.Services;
using SportRental.Admin.Services.Visibility;
using SportRental.Infrastructure.Data;
using SportRental.Shared.Services;
using SportRental.Shared.Time;

namespace SportRental.Admin.Api;

public static partial class Endpoints
{
    private const int AssistantCandidates = 200;

    /// <summary>Adres publiczny do linków. Bez ustawionej domeny wracamy do adresu, pod który przyszło żądanie.</summary>
    internal static (string BaseUrl, bool IsTrustedCanonical) ResolvePublicSeoBaseUrl(
        HttpContext httpContext, IConfiguration configuration, IHostEnvironment environment) =>
        ClientAppUrlResolver.TryResolveSecurityBaseUrl(configuration, environment, out var configured)
            ? (configured.TrimEnd('/'), true)
            : ($"{httpContext.Request.Scheme}://{httpContext.Request.Host.Value}".TrimEnd('/'), false);

    /// <summary>Szuka sprzętu dla zewnętrznego asystenta. Pokazuje tylko sklepy, których właściciel włączył widoczność.</summary>
    internal static async Task<FoundGear> FindGearAsync(
        HttpRequest request, IDbContextFactory<ApplicationDbContext> factory, string baseUrl,
        string? text, string? city, decimal? maxPrice, RentalPeriod? period, int take, CancellationToken ct)
    {
        await using var db = await factory.CreateSystemDbContextAsync(ct);
        var listings = PublicListings(db, null, listedOnly: true);

        if (!string.IsNullOrWhiteSpace(city))
        {
            var places = await listings.Where(p => p.City != null && p.City != "").Select(p => p.City!).Distinct().ToListAsync(ct);
            var wanted = PolishSearch.Plain(city.Trim());
            var same = places.Where(place => PolishSearch.Plain(place) == wanted).ToList();
            if (same.Count == 0)
                return new(0, [], places.Count == 0
                    ? "Żadna wypożyczalnia nie ma jeszcze oferty w tym katalogu."
                    : $"W tym mieście nic nie ma. Miasta z ofertą: {string.Join(", ", places.Order(StringComparer.CurrentCultureIgnoreCase).Take(40))}.");
            listings = listings.Where(p => same.Contains(p.City!));
        }

        foreach (var word in (text ?? "").Split(' ', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Take(6))
        {
            var pattern = PolishSearch.Pattern(word);
            listings = listings.Where(p => EF.Functions.Like(PolishSearch.Plain(p.Name), pattern, "\\")
                || (p.Category != null && EF.Functions.Like(PolishSearch.Plain(p.Category), pattern, "\\"))
                || (p.Description != null && EF.Functions.Like(PolishSearch.Plain(p.Description), pattern, "\\")));
        }
        if (maxPrice is { } limit)
            listings = listings.Where(p => p.DailyPrice > 0m && p.DailyPrice <= limit);

        var total = await listings.CountAsync(ct);
        var rows = await listings.OrderByDescending(p => p.IsAvailable).ThenBy(p => p.DailyPrice == 0m).ThenBy(p => p.DailyPrice).ThenBy(p => p.Id)
            .Take(period is null ? take : AssistantCandidates).ToListAsync(ct);
        if (rows.Count == 0)
            return new(0, [], "Nic nie pasuje. Spróbuj jednego ogólnego słowa, np. „narty”, albo pomiń miasto.");

        CatalogAvailability? stock = null;
        if (period is not null)
        {
            stock = await CatalogAvailability.ForBatchAsync(db, rows, period, DateTime.UtcNow, ct);
            await stock.LoadRatesAsync(db, [.. rows.Select(p => p.Id)], ct);
        }

        var shown = rows.Select(row => Present(row, request, stock)).ToList();
        if (period is not null)
            shown = [.. shown.OrderByDescending(p => p.IsAvailable).ThenBy(p => p.PeriodPrice ?? p.DailyPrice).ThenBy(p => p.Id)];
        var when = period is null ? "" : $"?{period.ToQueryString()}";
        return new(total,
            [.. shown.Take(take).Select(p => new GearOffer(p.Name, p.Category, p.TenantName ?? "", p.City, p.DailyPrice > 0m ? p.DailyPrice : null, p.HourlyPrice is > 0m ? p.HourlyPrice : null,
                period is null ? null : p.IsAvailable, period is null ? null : p.AvailableQuantity, p.PeriodPrice, period is null ? null : p.AvailabilityMessage,
                $"{baseUrl}/products/{p.Id:D}{when}"))],
            period is null ? "Podaj termin odbioru i zwrotu, żeby sprawdzić wolne sztuki i cenę za cały okres."
                : total > AssistantCandidates ? "Sprawdzono 200 najtańszych pozycji. Zawęź pytanie, żeby zobaczyć pozostałe." : null);
    }

    internal static async Task<FoundGoods> FindGoodsAsync(
        IDbContextFactory<ApplicationDbContext> factory, string baseUrl, string? text, int take, CancellationToken ct)
    {
        await using var db = await factory.CreateSystemDbContextAsync(ct);
        var goods = Services.Sales.SaleCatalog.Offered(db).Where(p => p.StockQuantity > 0 && db.Tenants.Any(t => t.Id == p.TenantId && t.SearchVisible == true));
        foreach (var word in (text ?? "").Split(' ', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Take(6))
        {
            var pattern = PolishSearch.Pattern(word);
            goods = goods.Where(p => EF.Functions.Like(PolishSearch.Plain(p.Name), pattern, "\\")
                || (p.Category != null && EF.Functions.Like(PolishSearch.Plain(p.Category), pattern, "\\"))
                || (p.Producer != null && EF.Functions.Like(PolishSearch.Plain(p.Producer), pattern, "\\")));
        }

        var total = await goods.CountAsync(ct);
        var rows = await goods.OrderBy(p => p.Price).ThenBy(p => p.Id).Take(take).Select(p => new
        {
            p.Id, p.Name, p.Producer, p.Price, p.StockQuantity,
            Shop = db.Tenants.Where(t => t.Id == p.TenantId).Select(t => new { t.Name, t.SaleShippingPrice }).FirstOrDefault(),
            Company = db.CompanyInfos.Where(c => c.TenantId == p.TenantId).Select(c => new { c.Name, c.City }).FirstOrDefault()
        }).ToListAsync(ct);
        return new(total, [.. rows.Select(p => new GoodsOffer(p.Name, p.Producer, Services.Sales.SaleCatalog.ShopName(p.Company?.Name, p.Shop?.Name),
            p.Company?.City, p.Price, p.StockQuantity, p.Shop?.SaleShippingPrice, $"{baseUrl}/goods/{p.Id:D}"))],
            total == 0 ? "Nic nie pasuje. Spróbuj jednego ogólnego słowa, np. „wosk”." : null);
    }
}
