using Microsoft.EntityFrameworkCore;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;

namespace SportRental.Admin.Services.Guards;

internal sealed record StockIssued;
internal sealed record StockNotIssued(string Reason);
internal union StockIssueResult(StockIssued, StockNotIssued);

/// <summary>
/// Adjust the physical counter in the caller's serializable transaction. A booking
/// reserves a time slot, but the last borrower may not yet have returned the equipment.
/// </summary>
internal static class StockCustody
{
    internal static async Task<StockIssueResult> IssueAsync(
        ApplicationDbContext db, bool postgres, Rental rental, DateTime nowUtc, CancellationToken ct)
    {
        var quantities = await QuantitiesAsync(db, rental.Id, ct);
        if (quantities.Count == 0)
            return new StockNotIssued("Wynajem nie zawiera sprzętu do wydania.");

        var ids = quantities.Keys.ToArray();
        var products = await LockAsync(db, postgres, rental.TenantId, ids, ct);
        if (products.Count != ids.Length)
            return new StockNotIssued("Nie znaleziono wszystkich pozycji wynajmu w magazynie.");

        // Exclude the order being fulfilled, but protect today's other reservations
        // and holds. An earlier handover also needs all the time before its start.
        var current = await CurrentInventory.Query(db, rental.TenantId, nowUtc, excludeRentalId: rental.Id)
            .Where(s => ids.Contains(s.Product.Id))
            .Select(s => new { s.Product.Id, s.Free, s.Issued })
            .ToDictionaryAsync(s => s.Id, ct);
        var early = rental.StartDateUtc > nowUtc
            ? await InventoryAvailability.ForTenantAsync(db, rental.TenantId, ids, nowUtc,
                rental.StartDateUtc, nowUtc, ct, excludeRentalId: rental.Id)
            : null;

        foreach (var product in products)
        {
            if (!current.TryGetValue(product.Id, out var state) || !CanRent(product))
                return new StockNotIssued($"„{product.Name}” jest wyłączony z oferty lub w serwisie.");

            var free = early is null
                ? state.Free
                : Math.Min(state.Free, early.Free(product.Id, product.AvailableQuantity));
            if (quantities[product.Id] > free)
                return new StockNotIssued($"Nie można wydać „{product.Name}”. Potrzeba {quantities[product.Id]} szt., dostępnych jest {free} szt.");
        }

        // Do not change any tracked entity until every position passes.
        foreach (var product in products)
            product.HowManyRented = checked((int)(current[product.Id].Issued + quantities[product.Id]));
        return new StockIssued();
    }

    internal static async Task ReleaseAsync(
        ApplicationDbContext db, bool postgres, Guid tenantId, Guid rentalId, CancellationToken ct)
    {
        // Cancellation can start with a system context. Scope the custody update
        // to the shop of the already locked and authorized rental.
        db.RequireTenant(tenantId);
        var quantities = await QuantitiesAsync(db, rentalId, ct);
        if (quantities.Count == 0) return;
        var products = await LockAsync(db, postgres, tenantId, [.. quantities.Keys], ct);
        foreach (var product in products)
            product.HowManyRented = (int)Math.Max(0L, product.HowManyRented - quantities[product.Id]);
    }

    internal static bool CanRent(Product product) =>
        product.IsActive && product.Available && !product.Disabled && !product.IsDeleted && product.AvailableQuantity > 0;

    private static Task<Dictionary<Guid, long>> QuantitiesAsync(ApplicationDbContext db, Guid rentalId, CancellationToken ct) =>
        db.RentalItems.AsNoTracking()
            .Where(i => i.RentalId == rentalId && i.Quantity > 0)
            .GroupBy(i => i.ProductId)
            .Select(g => new { Id = g.Key, Quantity = g.Sum(i => (long)i.Quantity) })
            .ToDictionaryAsync(i => i.Id, i => i.Quantity, ct);

    internal static Task<List<Product>> LockAsync(
        ApplicationDbContext db, bool postgres, Guid tenantId, Guid[] ids, CancellationToken ct) =>
        (postgres
            ? db.Products.FromSqlInterpolated(
                $"SELECT * FROM \"Products\" WHERE \"TenantId\" = {tenantId} AND \"Id\" = ANY({ids}) ORDER BY \"Id\" FOR UPDATE")
            : db.Products.Where(p => p.TenantId == tenantId && ids.Contains(p.Id)))
        .ToListAsync(ct);
}
