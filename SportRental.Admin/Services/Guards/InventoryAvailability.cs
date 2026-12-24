using Microsoft.EntityFrameworkCore;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;

namespace SportRental.Admin.Services.Guards;

/// <summary>
/// Peak concurrent use of interchangeable units, including unexpired holds.
/// Read again inside the serializable write transaction before promising stock.
/// </summary>
internal sealed class InventoryAvailability
{
    private readonly Dictionary<Guid, int> _reserved = [];
    private readonly HashSet<Guid> _fullyBooked = [];

    public IReadOnlySet<Guid> FullyBooked => _fullyBooked;

    public int Free(Guid productId, int capacity) =>
        Math.Max(0, Math.Max(0, capacity) - _reserved.GetValueOrDefault(productId));

    public static Task<InventoryAvailability> ForTenantAsync(
        ApplicationDbContext db, Guid tenantId, Guid[] productIds,
        DateTime startUtc, DateTime endUtc, DateTime nowUtc, CancellationToken ct,
        Guid? excludeRentalId = null, Guid[]? excludeHoldIds = null)
    {
        ArgumentOutOfRangeException.ThrowIfEqual(tenantId, Guid.Empty);
        var products = db.Products.IgnoreQueryFilters()
            .Where(p => p.TenantId == tenantId && productIds.Contains(p.Id));
        return ReadAsync(db, products, startUtc, endUtc, nowUtc, ct, excludeRentalId, excludeHoldIds);
    }

    /// <summary>
    /// The caller supplies the visible product scope, either a tenant or filtered
    /// marketplace products. Join on BOTH keys so a different shop cannot affect
    /// the advertised stock. No customer data or hold identifiers leave the query.
    /// </summary>
    public static async Task<InventoryAvailability> ReadAsync(
        ApplicationDbContext db, IQueryable<Product> products,
        DateTime startUtc, DateTime endUtc, DateTime nowUtc, CancellationToken ct,
        Guid? excludeRentalId = null, Guid[]? excludeHoldIds = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(endUtc, startUtc);
        var blockingRentals = db.Rentals.IgnoreQueryFilters().WhereInventoryBlocking()
            .Where(r => r.StartDateUtc < endUtc && r.EndDateUtc > startUtc);
        if (excludeRentalId.HasValue)
            blockingRentals = blockingRentals.Where(rental => rental.Id != excludeRentalId.Value);

        var rentals = db.RentalItems.IgnoreQueryFilters()
            .Join(blockingRentals, item => item.RentalId, rental => rental.Id,
                (item, rental) => new
                {
                    item.ProductId, rental.TenantId, rental.StartDateUtc, rental.EndDateUtc, item.Quantity
                });
        var holds = db.ReservationHolds.IgnoreQueryFilters()
            .Where(h => h.ExpiresAtUtc > nowUtc && h.StartDateUtc < endUtc && h.EndDateUtc > startUtc);
        if (excludeHoldIds is { Length: > 0 })
            holds = holds.Where(h => !excludeHoldIds.Contains(h.Id));

        var intervals = rentals.Concat(holds.Select(h => new
            {
                h.ProductId, h.TenantId, h.StartDateUtc, h.EndDateUtc, h.Quantity
            }))
            .Join(products, i => new { i.TenantId, i.ProductId }, p => new { p.TenantId, ProductId = p.Id },
                (i, p) => new { i.ProductId, i.StartDateUtc, i.EndDateUtc, i.Quantity, p.AvailableQuantity })
            .Where(i => i.Quantity > 0 && i.EndDateUtc > i.StartDateUtc)
            .OrderBy(i => i.ProductId)
            .ThenBy(i => i.StartDateUtc);

        var result = new InventoryAvailability();
        var active = new PriorityQueue<int, DateTime>();
        Guid? current = null;
        long occupied = 0;
        await foreach (var interval in intervals.AsAsyncEnumerable().WithCancellation(ct))
        {
            if (current != interval.ProductId)
            {
                current = interval.ProductId;
                active.Clear();
                occupied = 0;
            }

            // Half-open intervals: a return at 10:00 frees a unit for a 10:00 pickup.
            while (active.TryPeek(out var quantity, out var end) && end <= interval.StartDateUtc)
            {
                active.Dequeue();
                occupied -= quantity;
            }
            active.Enqueue(interval.Quantity, interval.EndDateUtc);
            occupied += interval.Quantity;
            var peak = (int)Math.Min(int.MaxValue, occupied);
            if (peak > result._reserved.GetValueOrDefault(interval.ProductId))
                result._reserved[interval.ProductId] = peak;
            if (peak >= interval.AvailableQuantity)
                result._fullyBooked.Add(interval.ProductId);
        }
        return result;
    }
}
