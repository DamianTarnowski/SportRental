using Microsoft.EntityFrameworkCore;
using SportRental.Admin.Api;
using SportRental.Admin.Data;
using SportRental.Admin.Payments;
using SportRental.Admin.Services.Search;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;
using SportRental.Shared.Models;

namespace SportRental.Admin.Services.Sales;

internal sealed record SalePriced(List<CheckoutSalePayload> Sales, List<TenantStripeConnectRouting> Routings);
internal sealed record SaleProblem(string Code, string Message);
internal union SalePricing(SalePriced, SaleProblem);

/// <summary>Publiczna oferta towarów i jej wycena przed płatnością. Klient nigdy nie wybiera wypożyczalni z góry.</summary>
internal static class SaleCatalog
{
    internal const int MaxQuantity = 99;
    internal const int MaxLines = 50;
    internal const string SoldOut = "sale.sold_out";
    internal const string Unavailable = "sale.unavailable";
    internal const string Invalid = "sale.invalid";
    internal const string NoShipping = "sale.no_shipping";

    internal static async Task<SaleProductPage> ReadAsync(
        ApplicationDbContext db, Guid? tenantId, IReadOnlyCollection<Guid>? ids, string? search, int take, CancellationToken ct)
    {
        var query = Offered(db);
        if (tenantId is { } tenant)
            query = query.Where(p => p.TenantId == tenant);
        if (ids is { Count: > 0 })
        {
            var wanted = ids.ToList();
            query = query.Where(p => wanted.Contains(p.Id));
        }
        else
        {
            query = query.Where(p => p.StockQuantity > 0);
        }

        if (!string.IsNullOrWhiteSpace(search))
        {
            var pattern = PolishSearch.Pattern(search);
            query = query.Where(p => EF.Functions.Like(PolishSearch.Plain(p.Name), pattern, "\\")
                || (p.Category != null && EF.Functions.Like(PolishSearch.Plain(p.Category), pattern, "\\"))
                || (p.Producer != null && EF.Functions.Like(PolishSearch.Plain(p.Producer), pattern, "\\")));
        }

        var total = await query.CountAsync(ct);
        var rows = await query.OrderByDescending(p => p.StockQuantity > 0).ThenBy(p => p.Name).ThenBy(p => p.Id)
            .Take(Math.Clamp(take, 1, 100))
            .Select(p => new
            {
                Product = p,
                Shop = db.Tenants.IgnoreQueryFilters().Where(t => t.Id == p.TenantId)
                    .Select(t => new { t.Name, t.SaleShippingPrice }).FirstOrDefault(),
                Company = db.CompanyInfos.IgnoreQueryFilters().Where(c => c.TenantId == p.TenantId).Select(c => new { c.Name, c.City }).FirstOrDefault()
            })
            .ToListAsync(ct);
        return new([.. rows.Select(row => new SaleProductDto
        {
            Id = row.Product.Id,
            TenantId = row.Product.TenantId,
            TenantName = ShopName(row.Company?.Name, row.Shop?.Name),
            City = row.Company?.City,
            Name = row.Product.Name,
            Category = row.Product.Category,
            Producer = row.Product.Producer,
            Description = row.Product.Description,
            ImageUrl = row.Product.ImageUrl,
            ImageBasePath = row.Product.ImageBasePath,
            ImageVariantWidths = row.Product.ImageVariantWidths,
            Price = row.Product.Price,
            Available = Math.Clamp(row.Product.StockQuantity, 0, MaxQuantity),
            ShippingPrice = row.Shop?.SaleShippingPrice
        })], total);
    }

    /// <summary>Nazwa, pod którą klient widzi tę wypożyczalnię także przy sprzęcie w katalogu.</summary>
    internal static string ShopName(string? company, string? tenant) =>
        LegacyPublicTextNormalizer.Normalize(string.IsNullOrWhiteSpace(company) ? tenant : company.Trim()) ?? "Wypożyczalnia";

    /// <summary>Liczy zamówienie z aktualnych cen i stanów. Oczekiwane ceny służą tylko do wykrycia, że klient widział inne.</summary>
    internal static async Task<SalePricing> PriceAsync(
        ApplicationDbContext db, IReadOnlyList<CheckoutSaleRequest> requests, CancellationToken ct)
    {
        if (requests.Count == 0 || requests.Any(r => r?.Items is not { Count: > 0 } || r.Items.Any(i => i is null)) ||
            requests.Select(r => r.TenantId).Distinct().Count() != requests.Count ||
            requests.Sum(r => r.Items.Count) > MaxLines)
            return new SaleProblem(Invalid, "Sprawdź towary w koszyku i spróbuj ponownie.");
        if (requests.Any(r => SampleCatalog.IsSample(r.TenantId)))
            return new SaleProblem("checkout.preview_only", SampleCatalog.PreviewMessage);

        var ids = requests.SelectMany(r => r.Items).Select(i => i.ProductId).ToList();
        if (ids.Distinct().Count() != ids.Count ||
            requests.SelectMany(r => r.Items).Any(i => i.Quantity is < 1 or > MaxQuantity))
            return new SaleProblem(Invalid, "Sprawdź liczbę sztuk w koszyku.");

        var products = await Offered(db).Where(p => ids.Contains(p.Id))
            .Select(p => new { p.Id, p.TenantId, p.Name, p.Price, p.StockQuantity })
            .ToDictionaryAsync(p => p.Id, ct);
        var tenantIds = requests.Select(r => r.TenantId).ToList();
        var shops = await db.Tenants.IgnoreQueryFilters().AsNoTracking().Where(t => tenantIds.Contains(t.Id))
            .Select(t => new
            {
                t.Id, t.Name, t.IsDemo, t.SaleShippingPrice, t.StripeConnectedAccountId, t.PlatformFeePercent,
                Company = db.CompanyInfos.IgnoreQueryFilters().Where(c => c.TenantId == t.Id).Select(c => c.Name).FirstOrDefault()
            })
            .ToDictionaryAsync(t => t.Id, ct);

        var sales = new List<CheckoutSalePayload>();
        foreach (var request in requests.OrderBy(r => r.TenantId))
        {
            if (!shops.TryGetValue(request.TenantId, out var shop))
                return new SaleProblem(Unavailable, "Ten sklep nie prowadzi już sprzedaży. Usuń jego towary z koszyka.");

            var lines = new List<CheckoutSaleLinePayload>();
            foreach (var item in request.Items.OrderBy(i => i.ProductId))
            {
                if (!products.TryGetValue(item.ProductId, out var product) || product.TenantId != request.TenantId)
                    return new SaleProblem(Unavailable, "Jeden z towarów nie jest już w sprzedaży. Usuń go z koszyka.");
                if (product.StockQuantity < item.Quantity)
                    return new SaleProblem(SoldOut, product.StockQuantity == 0
                        ? $"„{product.Name}” właśnie się skończył. Usuń go z koszyka."
                        : $"Zostało tylko {product.StockQuantity} szt. towaru „{product.Name}”. Zmień liczbę sztuk.");
                if (product.Price != item.ExpectedPrice)
                    return new SaleProblem(CheckoutPriceChanged.Code, CheckoutPriceChanged.Message);
                lines.Add(new(product.Id, product.Name, item.Quantity, product.Price));
            }

            ShippingAddress? address = null;
            var shippingPrice = 0m;
            if (request.Shipping is { } shipping)
            {
                if (shop.SaleShippingPrice is not { } price)
                    return new SaleProblem(NoShipping, $"{ShopName(shop.Company, shop.Name)} nie wysyła towarów. Wybierz odbiór na miejscu.");
                if (price != shipping.ExpectedPrice)
                    return new SaleProblem(CheckoutPriceChanged.Code, CheckoutPriceChanged.Message);
                if (shipping.Address is not { } entered)
                    return new SaleProblem(Invalid, "Podaj adres wysyłki.");
                if (entered.Problem() is { } problem)
                    return new SaleProblem(Invalid, problem);
                address = entered.Normalized();
                shippingPrice = price;
            }

            var amount = lines.Sum(line => line.Subtotal);
            if (amount <= 0m)
                return new SaleProblem(Invalid, "Kwota zakupów musi być większa od zera.");
            sales.Add(new()
            {
                TenantId = shop.Id,
                TenantName = ShopName(shop.Company, shop.Name),
                Delivery = address is null ? SaleDelivery.Pickup : SaleDelivery.Shipping,
                Address = address,
                Lines = lines,
                ItemsAmount = amount,
                ShippingAmount = shippingPrice
            });
        }

        return new SalePriced(sales, [.. sales.Select(sale => shops[sale.TenantId])
            .Select(shop => new TenantStripeConnectRouting(shop.Id, shop.IsDemo, shop.StripeConnectedAccountId, shop.PlatformFeePercent))]);
    }

    internal static IQueryable<SaleProduct> Offered(ApplicationDbContext db) =>
        db.SaleProducts.IgnoreQueryFilters().AsNoTracking().Where(p => p.IsActive && !p.IsDeleted && p.Price > 0m
            && db.Tenants.IgnoreQueryFilters().Any(t => t.Id == p.TenantId && !t.IsDemo));
}
