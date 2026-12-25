using Microsoft.EntityFrameworkCore;
using SportRental.Admin.Services.Guards;
using SportRental.Admin.Services.Search;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;
using SportRental.Shared.Time;

namespace SportRental.Admin.Services.Rentals;

internal sealed record RentalCardIndex(
    Dictionary<Guid, Customer> Customers, Dictionary<Guid, string> ProductNames);

/// <summary>Load only the names used on a page and the current set of search suggestions.</summary>
internal static class CounterLookup
{
    internal const int Limit = 12;

    private static IQueryable<Customer> Cards(IQueryable<Customer> query) =>
        query.Select(c => new Customer
        {
            Id = c.Id, TenantId = c.TenantId, FullName = c.FullName,
            PhoneNumber = c.PhoneNumber, Email = c.Email, CompanyName = c.CompanyName, Nip = c.Nip,
            TrustLevel = c.TrustLevel, TrustCompletedRentalsCount = c.TrustCompletedRentalsCount,
            TrustAverageScore = c.TrustAverageScore, TrustIncidentCount = c.TrustIncidentCount,
            TrustLevelManualOverride = c.TrustLevelManualOverride
        });

    internal static async Task<RentalCardIndex> ForPageAsync(
        ApplicationDbContext db, RentalListPage page, Guid? product, Guid? customer, CancellationToken ct)
    {
        var people = page.Rows.Select(r => r.CustomerId).ToHashSet();
        var equipment = page.Rows.SelectMany(r => r.Items).Select(i => i.ProductId).ToHashSet();
        // Keep the filter label even when no rental on this page matches.
        if (customer is { } account) people.Add(account);
        if (product is { } item) equipment.Add(item);
        var customerIds = people.ToArray();
        var productIds = equipment.ToArray();
        Dictionary<Guid, Customer> contacts = customerIds.Length == 0 ? [] :
            await Cards(db.Customers.AsNoTracking().Where(c => customerIds.Contains(c.Id))).ToDictionaryAsync(c => c.Id, ct);
        Dictionary<Guid, string> names = productIds.Length == 0 ? [] : await db.Products.AsNoTracking()
            .Where(p => productIds.Contains(p.Id)).Select(p => new { p.Id, p.Name })
            .ToDictionaryAsync(p => p.Id, p => p.Name, ct);
        return new RentalCardIndex(contacts, names);
    }

    internal static Task<List<Customer>> CustomersAsync(ApplicationDbContext db, string? text, CancellationToken ct)
    {
        var query = db.Customers.AsNoTracking();
        if (!string.IsNullOrWhiteSpace(text))
        {
            var pattern = $"%{SearchService.EscapeLikePattern(text.Trim())}%";
            query = query.Where(c => EF.Functions.ILike(c.FullName, pattern, "\\") ||
                c.Email != null && EF.Functions.ILike(c.Email, pattern, "\\") ||
                c.PhoneNumber != null && EF.Functions.ILike(c.PhoneNumber, pattern, "\\") ||
                c.CompanyName != null && EF.Functions.ILike(c.CompanyName, pattern, "\\"));
        }
        return Cards(query.OrderBy(c => c.FullName).ThenBy(c => c.Id).Take(Limit)).ToListAsync(ct);
    }

    private static IQueryable<Product> Rentable(ApplicationDbContext db) =>
        db.Products.AsNoTracking().Where(p => p.IsActive && p.Available &&
            !p.Disabled && !p.IsDeleted && p.AvailableQuantity > 0);

    internal static Task<List<Product>> ProductsAsync(ApplicationDbContext db, string? text, CancellationToken ct)
    {
        var query = Rentable(db);
        var exact = text?.Trim().ToLowerInvariant() ?? "";
        if (!string.IsNullOrEmpty(exact))
        {
            var pattern = $"%{SearchService.EscapeLikePattern(text!.Trim())}%";
            query = query.Where(p => EF.Functions.ILike(p.Name, pattern, "\\") ||
                EF.Functions.ILike(p.Sku, pattern, "\\") ||
                p.Category != null && EF.Functions.ILike(p.Category, pattern, "\\"));
        }
        var ordered = exact.Length == 0
            ? query.OrderBy(p => p.Name)
            : query.OrderByDescending(p => p.Sku.ToLower() == exact).ThenBy(p => p.Name);
        return ordered.ThenBy(p => p.Id).Take(Limit).ToListAsync(ct);
    }

    internal static async Task<Product?> ByCodeAsync(
        ApplicationDbContext db, Guid? id, string? code, CancellationToken ct)
    {
        var query = Rentable(db);
        if (id is { } key)
            return await query.SingleOrDefaultAsync(p => p.Id == key, ct);
        if (string.IsNullOrWhiteSpace(code))
            return null;

        var sku = code.Trim();
        // (TenantId, Sku) is unique. Try the indexed exact match before
        // considering case folds or the eight-character label prefix.
        var exact = await query.SingleOrDefaultAsync(p => p.Sku == sku, ct);
        if (exact is not null)
            return exact;
        var lower = sku.ToLowerInvariant();
        var options = await query.Where(p => p.Sku.ToLower() == lower).Take(2).ToListAsync(ct);
        if (options.Count != 0)
            return options.Count == 1 ? options[0] : null;
        if (lower.Length != 10 || !lower.StartsWith("sr", StringComparison.Ordinal) || !lower[2..].All(char.IsAsciiHexDigit))
            return null;
        var prefix = lower[2..];
        var matching = await query.Where(p => p.Id.ToString().StartsWith(prefix)).Take(2).ToListAsync(ct);
        return matching.Count == 1 ? matching[0] : null;
    }

    internal static async Task<(InventoryAvailability Inventory, Dictionary<Guid, int>? Current)> AvailabilityAsync(
        ApplicationDbContext db, Guid shop, Guid[] productIds, RentalPeriod period,
        Guid? excludeRental, bool alreadyIssued, DateTime now, CancellationToken ct)
    {
        var inventory = await InventoryAvailability.ForTenantAsync(
            db, shop, productIds, period.StartUtc, period.EndUtc, now, ct, excludeRentalId: excludeRental);
        var current = productIds.Length != 0 && !alreadyIssued && period.StartUtc <= now && now < period.EndUtc
            ? await CurrentInventory.Query(db, shop, now, excludeRental, productIds)
                .Select(s => new { s.Product.Id, s.Free })
                .ToDictionaryAsync(s => s.Id, s => s.Free, ct)
            : null;
        return (inventory, current);
    }
}
