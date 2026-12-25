using Microsoft.EntityFrameworkCore;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;

namespace SportRental.Admin.Services.Guards;

/// <summary>
/// A point-in-time stock check for the shop floor. Physically issued items stay out until
/// returned, also after their due date. Do not double-count the legacy custody counter.
/// For a requested future interval use <see cref="InventoryAvailability"/> instead.
/// </summary>
internal static class CurrentInventory
{
    internal sealed class Row
    {
        public required Product Product { get; init; }
        public long Issued { get; init; }
        public long Reserved { get; init; }
        public int Free { get; init; }
    }

    internal static IQueryable<Row> Query(
        ApplicationDbContext db, Guid tenantId, DateTime nowUtc, Guid? excludeRentalId = null, Guid[]? productIds = null)
    {
        ArgumentOutOfRangeException.ThrowIfEqual(tenantId, Guid.Empty);
        var bookings = db.Rentals.AsNoTracking().WhereInventoryBlocking()
            .Where(r => r.TenantId == tenantId &&
                (r.IssuedAtUtc != null || (r.StartDateUtc <= nowUtc && r.EndDateUtc > nowUtc)));
        if (excludeRentalId is { } id)
            bookings = bookings.Where(r => r.Id != id);

        var rented = db.RentalItems.AsNoTracking().Where(i => i.Quantity > 0)
            .Join(bookings, i => i.RentalId, r => r.Id, (item, rental) => new
            {
                item.ProductId,
                Issued = rental.IssuedAtUtc != null ? (long)item.Quantity : 0L,
                Reserved = rental.IssuedAtUtc == null ? (long)item.Quantity : 0L
            });
        var held = db.ReservationHolds.AsNoTracking()
            .Where(h => h.TenantId == tenantId && h.Quantity > 0 && h.ExpiresAtUtc > nowUtc
                && h.StartDateUtc <= nowUtc && h.EndDateUtc > nowUtc)
            .Select(h => new { h.ProductId, Issued = 0L, Reserved = (long)h.Quantity });
        var products = db.Products.AsNoTracking().Where(p => p.TenantId == tenantId && !p.IsDeleted);
        if (productIds is not null)
        {
            rented = rented.Where(i => productIds.Contains(i.ProductId));
            held = held.Where(i => productIds.Contains(i.ProductId));
            products = products.Where(p => productIds.Contains(p.Id));
        }
        var occupied = rented.Concat(held).GroupBy(i => i.ProductId)
            .Select(g => new
            {
                ProductId = g.Key,
                Issued = g.Sum(i => i.Issued),
                Reserved = g.Sum(i => i.Reserved)
            });

        return products
            .LeftJoin(occupied, p => p.Id, i => i.ProductId, (product, counts) => new
            {
                Product = product,
                Issued = Math.Max((long)product.HowManyRented, (long?)counts!.Issued ?? 0L),
                Reserved = (long?)counts!.Reserved ?? 0L
            })
            .Select(s => new Row
            {
                Product = s.Product,
                Issued = s.Issued,
                Reserved = s.Reserved,
                Free = s.Product.IsActive && s.Product.Available && !s.Product.Disabled
                    ? (int)Math.Max(0L, (long)s.Product.AvailableQuantity - s.Issued - s.Reserved)
                    : 0
            });
    }
}
