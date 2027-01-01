using Microsoft.EntityFrameworkCore;
using SportRental.Infrastructure.Data;
using SportRental.Admin.Services.Sales;
using SportRental.Infrastructure.Domain;
using SportRental.Shared.Formatting;
using SportRental.Shared.Time;
using Ziarno.Polish;

namespace SportRental.Admin.Services.Search;

public enum SearchHitType { Customer, Product, Rental, Goods, Order }

public record SearchHit(
    SearchHitType Type,
    string Title,
    string Subtitle,
    string Url);

/// <summary>
/// Globalne wyszukiwanie w panelu partnera (klient, produkt, umowa, telefon) wzbogacone o
/// fleksyjne dopasowanie języka polskiego (<see cref="PolishNames"/>) oraz normalizację numerów
/// telefonów (<see cref="PolishNames.PhoneKey"/>) z pakietu <c>Ziarno</c>.
/// </summary>
public class SearchService
{
    private readonly IDbContextFactory<ApplicationDbContext> _dbFactory;

    public SearchService(IDbContextFactory<ApplicationDbContext> dbFactory)
    {
        _dbFactory = dbFactory;
    }

    public async Task<List<SearchHit>> SearchAsync(
        Guid tenantId,
        string query,
        int max = 8,
        CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        db.RequireTenant(tenantId);

        if (string.IsNullOrWhiteSpace(query) || query.Trim().Length < 2)
            return new List<SearchHit>();

        var trimmed = query.Trim();
        var escaped = EscapeLikePattern(trimmed);
        var plain = PolishSearch.Plain(trimmed);
        var plainPattern = PolishSearch.Pattern(trimmed);
        var pattern = $"%{escaped}%";
        var terms = PolishNames.Terms(trimmed);
        var prefilter = PolishNames.Prefilter(terms);
        var prefilterPattern = !string.IsNullOrWhiteSpace(prefilter) && prefilter.All(static c => c < 128)
            ? $"%{EscapeLikePattern(prefilter)}%"
            : null;
        var phoneKey = PolishNames.PhoneKey(trimmed);

        // 1. Klienci — dopasowanie ILIKE (z eskejpowaniem %, _, \) + fleksja polska + osobna ścieżka 9-cyfrowego klucza telefonu
        var customerRows = await db.Customers.AsNoTracking()
            .Where(c => EF.Functions.Like(PolishSearch.Plain(c.FullName), plainPattern, "\\")
                || (prefilterPattern != null && EF.Functions.ILike(c.FullName, prefilterPattern, "\\"))
                || (c.Email != null && EF.Functions.ILike(c.Email, pattern, "\\"))
                || (c.PhoneNumber != null && EF.Functions.ILike(c.PhoneNumber, pattern, "\\")))
            .OrderBy(c => c.FullName)
            .Take(Math.Max(max * 12, 80))
            .Select(c => new { c.Id, c.FullName, c.Email, c.PhoneNumber })
            .ToListAsync(ct);

        if (phoneKey.Length >= 6)
        {
            var tail3 = phoneKey[^3..];
            var phoneRows = await db.Customers.AsNoTracking()
                .Where(c => c.PhoneNumber != null)
                .OrderBy(c => c.PhoneNumber!.Contains(tail3) ? 0 : 1)
                .ThenBy(c => c.FullName)
                .Take(250)
                .Select(c => new { c.Id, c.FullName, c.Email, c.PhoneNumber })
                .ToListAsync(ct);

            var existingIds = customerRows.Select(c => c.Id).ToHashSet();
            foreach (var row in phoneRows)
            {
                if (existingIds.Add(row.Id))
                {
                    customerRows.Add(row);
                }
            }
        }

        if (customerRows.Count == 0 && terms.Count > 0)
        {
            customerRows = await db.Customers.AsNoTracking()
                .OrderBy(c => c.FullName)
                .Take(250)
                .Select(c => new { c.Id, c.FullName, c.Email, c.PhoneNumber })
                .ToListAsync(ct);
        }

        var customers = customerRows
            .Where(c =>
                PolishSearch.Plain(c.FullName).Contains(plain, StringComparison.Ordinal) ||
                (c.Email != null && c.Email.Contains(trimmed, StringComparison.OrdinalIgnoreCase)) ||
                (c.PhoneNumber != null && c.PhoneNumber.Contains(trimmed, StringComparison.OrdinalIgnoreCase)) ||
                (phoneKey.Length >= 6 && PolishNames.PhoneKey(c.PhoneNumber).Contains(phoneKey, StringComparison.Ordinal)) ||
                (terms.Count > 0 && PolishNames.Matches(c.FullName, terms)))
            .Take(max)
            .Select(c => new SearchHit(
                SearchHitType.Customer,
                c.FullName,
                (c.PhoneNumber ?? c.Email) ?? "",
                $"/admin/customers?highlight={c.Id}"))
            .ToList();

        // 2. Produkty — nazwa, SKU, kategoria + polska fleksja (np. „rowerów górskich” -> „Rower górski”)
        var productRows = await db.Products.AsNoTracking()
            .Where(p => !p.IsDeleted
                && (EF.Functions.Like(PolishSearch.Plain(p.Name), plainPattern, "\\")
                    || (prefilterPattern != null && EF.Functions.ILike(p.Name, prefilterPattern, "\\"))
                    || EF.Functions.ILike(p.Sku, pattern, "\\")
                    || (p.Category != null && EF.Functions.Like(PolishSearch.Plain(p.Category), plainPattern, "\\"))))
            .OrderBy(p => p.Name)
            .Take(Math.Max(max * 8, 60))
            .Select(p => new { p.Id, p.Name, p.Sku, p.Category })
            .ToListAsync(ct);

        var products = productRows
            .Where(p =>
                PolishSearch.Plain(p.Name).Contains(plain, StringComparison.Ordinal) ||
                p.Sku.Contains(trimmed, StringComparison.OrdinalIgnoreCase) ||
                (p.Category != null && PolishSearch.Plain(p.Category).Contains(plain, StringComparison.Ordinal)) ||
                (terms.Count > 0 && PolishNames.Matches(p.Name, terms)))
            .Take(max)
            .Select(p => new SearchHit(
                SearchHitType.Product,
                p.Name,
                $"{p.Sku} · {p.Category ?? "—"}",
                $"/admin/products?highlight={p.Id}"))
            .ToList();

        // 3. Wynajmy — id (8 pierwszych znaków UUID) lub dopasowani klienci
        var matchedCustomerIds = customers
            .Select(h => Guid.TryParse(h.Url.Split("highlight=").LastOrDefault(), out var cid) ? cid : Guid.Empty)
            .Where(id => id != Guid.Empty)
            .ToList();

        var rentalRows = await db.Rentals.AsNoTracking()
            .Include(r => r.Customer)
            .Where(r => EF.Functions.ILike(r.Id.ToString(), pattern, "\\")
                || (r.Customer != null && EF.Functions.Like(PolishSearch.Plain(r.Customer.FullName), plainPattern, "\\"))
                || (matchedCustomerIds.Count > 0 && matchedCustomerIds.Contains(r.CustomerId)))
            .OrderByDescending(r => r.CreatedAtUtc)
            .Take(max)
            .Select(r => new
            {
                r.Id,
                CustomerName = r.Customer != null ? r.Customer.FullName : "—",
                r.StartDateUtc,
                r.EndDateUtc
            })
            .ToListAsync(ct);

        var rentals = rentalRows.Select(r => new SearchHit(
            SearchHitType.Rental,
            $"#{r.Id.ToString()[..8].ToUpperInvariant()} · {r.CustomerName}",
            $"{r.StartDateUtc.ToPolishTime():dd.MM HH:mm} – {r.EndDateUtc.ToPolishTime():dd.MM HH:mm}",
            $"/admin/rentals?highlight={r.Id}")).ToList();

        // 4. Towary na sprzedaż i ich zamówienia
        var goods = (await db.SaleProducts.AsNoTracking()
                .Where(p => !p.IsDeleted && EF.Functions.Like(PolishSearch.Plain(p.Name), plainPattern, "\\"))
                .OrderBy(p => p.Name).ThenBy(p => p.Id).Take(max)
                .Select(p => new { p.Name, p.Price, p.StockQuantity }).ToListAsync(ct))
            .Select(p => new SearchHit(SearchHitType.Goods, p.Name, $"{p.Price.Pln()} · na stanie {p.StockQuantity}", $"/admin/goods?q={Uri.EscapeDataString(p.Name)}"));
        var orders = (await SaleRegister.Match(db.SaleOrders.AsNoTracking(), trimmed)
                .OrderByDescending(o => o.CreatedAtUtc).ThenBy(o => o.Id).Take(max)
                .Select(o => new { o.Number, o.BuyerName, o.TotalAmount, o.CreatedAtUtc }).ToListAsync(ct))
            .Select(o => new SearchHit(SearchHitType.Order, $"{o.Number} · {o.BuyerName ?? "Sprzedaż przy ladzie"}",
                $"{o.CreatedAtUtc.ToPolishTime():dd.MM HH:mm} · {o.TotalAmount.Pln()}", $"/admin/sales?q={Uri.EscapeDataString(o.Number)}"));

        return [.. customers, .. products, .. goods, .. rentals, .. orders];
    }

    internal static string EscapeLikePattern(string input) =>
        input
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("%", "\\%", StringComparison.Ordinal)
            .Replace("_", "\\_", StringComparison.Ordinal);
}
