using Microsoft.EntityFrameworkCore;
using SportRental.Admin.Services.Guards;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;

namespace SportRental.Admin.Services.Search;

public sealed record PartnerProductStock(int Free, long Issued, long Reserved);

public sealed record PartnerProductPage(
    Guid TenantId, List<Product> Products, Dictionary<Guid, PartnerProductStock> Stock,
    List<string> Categories, int Page, int Total)
{
    internal const int Size = 24;
    internal int Pages => PageCount(Total);
    internal static int PageCount(int count) => Math.Max(1, (int)Math.Ceiling((double)count / Size));
}

internal sealed record PartnerProductQuery
{
    internal string? Search { get; init; }
    internal string[] Categories { get; init; } = [];
    internal bool ShowAvailable { get; init; } = true;
    internal bool ShowRented { get; init; } = true;
    internal bool ServiceOnly { get; init; }
    internal bool AvailableOnly { get; init; }
    internal Guid? Highlight { get; init; }

    internal async Task<PartnerProductPage> ReadAsync(
        ApplicationDbContext db, Guid tenantId, int page, DateTime nowUtc,
        List<string>? knownCategories = null, CancellationToken ct = default)
    {
        var query = CurrentInventory.Query(db, tenantId, nowUtc);
        if (ServiceOnly && Highlight is null)
            query = query.Where(row => !row.Product.IsActive);

        if (AvailableOnly || (ShowAvailable && !ShowRented))
            query = query.Where(row => row.Free > 0);
        if (!ShowAvailable && ShowRented)
            query = query.Where(row => row.Issued > 0);
        if (!ShowAvailable && !ShowRented)
            query = query.Where(row => false);

        if (Categories.Length > 0)
        {
            var selected = Categories.Select(c => c.Trim().ToLowerInvariant()).ToArray();
            query = query.Where(row => row.Product.Category != null &&
                selected.Contains(row.Product.Category.Trim().ToLower()));
        }

        if (!string.IsNullOrWhiteSpace(Search))
        {
            var pattern = PolishSearch.Pattern(Search);
            query = query.Where(row => EF.Functions.Like(PolishSearch.Plain(row.Product.Name), pattern, "\\")
                || EF.Functions.Like(PolishSearch.Plain(row.Product.Sku), pattern, "\\")
                || (row.Product.Category != null && EF.Functions.Like(PolishSearch.Plain(row.Product.Category), pattern, "\\")));
        }

        var count = await query.CountAsync(ct);
        var number = Math.Clamp(page, 1, PartnerProductPage.PageCount(count));
        var ordered = Highlight is Guid id
            ? query.OrderByDescending(row => row.Product.Id == id).ThenByDescending(row => row.Product.CreatedAtUtc)
            : query.OrderByDescending(row => row.Product.CreatedAtUtc);
        var rows = await ordered.ThenBy(row => row.Product.Id)
            .Skip((number - 1) * PartnerProductPage.Size)
            .Take(PartnerProductPage.Size)
            .ToListAsync(ct);
        var categories = knownCategories ?? await ReadCategoriesAsync(db, tenantId, ct);
        return new PartnerProductPage(tenantId, [.. rows.Select(row => row.Product)],
            rows.ToDictionary(row => row.Product.Id, row => new PartnerProductStock(row.Free, row.Issued, row.Reserved)),
            categories, number, count);
    }

    private static async Task<List<string>> ReadCategoriesAsync(ApplicationDbContext db, Guid tenantId, CancellationToken ct)
    {
        var categories = await db.Products.AsNoTracking().Where(p => p.TenantId == tenantId &&
                !p.IsDeleted && p.Category != null && p.Category.Trim() != "")
            .Select(p => p.Category!.Trim()).Distinct().ToListAsync(ct);
        return [.. categories.Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.Create(System.Globalization.CultureInfo.GetCultureInfo("pl-PL"), ignoreCase: true))];
    }
}
