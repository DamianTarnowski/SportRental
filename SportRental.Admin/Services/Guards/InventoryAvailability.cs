using Microsoft.EntityFrameworkCore;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;
using SportRental.Shared.Time;

namespace SportRental.Admin.Services.Guards;

/// <summary>
/// Peak concurrent use of interchangeable units, including unexpired holds.
/// Read again inside the serializable write transaction before promising stock.
/// </summary>
internal sealed class InventoryAvailability
{
    internal sealed class ProductCapacity
    {
        public Guid TenantId { get; init; }
        public Guid Id { get; init; }
        public int AvailableQuantity { get; init; }
    }

    private readonly Dictionary<Guid, int> _reserved = [];
    private readonly HashSet<Guid> _fullyBooked = [];

    /// <summary>Products with positive stock exhausted by bookings in this window.</summary>
    public IReadOnlySet<Guid> FullyBooked => _fullyBooked;

    public int Free(Guid productId, int capacity) =>
        Math.Max(0, Math.Max(0, capacity) - _reserved.GetValueOrDefault(productId));

    public static Task<InventoryAvailability> ForTenantAsync(
        ApplicationDbContext db, Guid tenantId, Guid[] productIds,
        DateTime startUtc, DateTime endUtc, DateTime nowUtc, CancellationToken ct,
        Guid? excludeRentalId = null, Guid[]? excludeHoldIds = null)
    {
        ArgumentOutOfRangeException.ThrowIfEqual(tenantId, Guid.Empty);
        if (productIds.Length == 0)
            return Task.FromResult(new InventoryAvailability());
        var products = db.Products.IgnoreQueryFilters()
            .Where(p => p.TenantId == tenantId && productIds.Contains(p.Id));
        return ReadAsync(db, products, startUtc, endUtc, nowUtc, ct, excludeRentalId, excludeHoldIds);
    }

    /// <summary>
    /// The caller supplies the visible product scope, either a tenant or filtered
    /// marketplace products. Join on BOTH keys so a different shop cannot affect
    /// the advertised stock. No customer data or hold identifiers leave the query.
    /// </summary>
    public static Task<InventoryAvailability> ReadAsync(
        ApplicationDbContext db, IQueryable<Product> products,
        DateTime startUtc, DateTime endUtc, DateTime nowUtc, CancellationToken ct,
        Guid? excludeRentalId = null, Guid[]? excludeHoldIds = null) =>
        ReadAsync(
            db,
            products.Select(p => new ProductCapacity
            {
                TenantId = p.TenantId,
                Id = p.Id,
                AvailableQuantity = p.AvailableQuantity
            }),
            startUtc, endUtc, nowUtc, ct, excludeRentalId, excludeHoldIds);

    public static async Task<InventoryAvailability> ReadAsync(
        ApplicationDbContext db, IQueryable<ProductCapacity> products,
        DateTime startUtc, DateTime endUtc, DateTime nowUtc, CancellationToken ct,
        Guid? excludeRentalId = null, Guid[]? excludeHoldIds = null)
    {
        var intervals = Allocations(db, products, startUtc, endUtc, nowUtc, excludeRentalId, excludeHoldIds);
        var result = new InventoryAvailability();
        var usage = new Occupancy();
        Guid? current = null;
        await foreach (var interval in intervals.AsAsyncEnumerable().WithCancellation(ct))
        {
            if (current != interval.ProductId)
            {
                current = interval.ProductId;
                usage.Reset();
            }
            var occupied = usage.Add(interval);
            if (occupied > result._reserved.GetValueOrDefault(interval.ProductId))
                result._reserved[interval.ProductId] = occupied;
            if (interval.AvailableQuantity > 0 && occupied >= interval.AvailableQuantity)
                result._fullyBooked.Add(interval.ProductId);
        }
        return result;
    }

    /// <summary>
    /// Peak usage for a single listing across a short, ordered series of windows.
    /// Merge window starts with allocation starts in one streaming database read.
    /// </summary>
    internal static async Task<int[]> PeaksAsync(
        ApplicationDbContext db, Guid shop, Guid product, IReadOnlyList<RentalPeriod> windows,
        DateTime nowUtc, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfEqual(shop, Guid.Empty);
        if (db.TenantId is { } scope && scope != shop)
            throw new InvalidOperationException("Kontekst wypożyczalni nie odpowiada sprawdzanej ofercie.");
        if (windows.Count == 0) return [];
        for (var i = 1; i < windows.Count; i++)
            if (windows[i].StartUtc < windows[i - 1].StartUtc)
                throw new ArgumentException("Windows must be sorted by pickup time.", nameof(windows));

        var products = db.Products.AsNoTracking()
            .Where(p => p.TenantId == shop && p.Id == product)
            .Select(p => new ProductCapacity
            {
                TenantId = p.TenantId,
                Id = p.Id,
                AvailableQuantity = p.AvailableQuantity
            });
        var intervals = Allocations(db, products, windows[0].StartUtc, windows.Max(w => w.EndUtc), nowUtc);
        var peaks = new int[windows.Count];
        var usage = new Occupancy();
        var next = 0;
        await foreach (var interval in intervals.AsAsyncEnumerable().WithCancellation(ct))
        {
            // Occupancy can peak at the start of a window even if no new
            // allocation starts within it. Releases alone never raise the peak.
            while (next < windows.Count && windows[next].StartUtc <= interval.StartDateUtc)
            {
                peaks[next] = usage.At(windows[next].StartUtc);
                next++;
            }
            var occupied = usage.Add(interval);
            for (var i = 0; i < next; i++)
                if (interval.StartDateUtc < windows[i].EndUtc)
                    peaks[i] = Math.Max(peaks[i], occupied);
        }
        for (; next < windows.Count; next++)
            peaks[next] = usage.At(windows[next].StartUtc);
        return peaks;
    }

    private sealed record Allocation(Guid ProductId, DateTime StartDateUtc, DateTime EndDateUtc,
        int Quantity, int AvailableQuantity);

    private sealed class Occupancy
    {
        private readonly PriorityQueue<int, DateTime> _active = new();
        private long _occupied;

        public void Reset()
        {
            _active.Clear();
            _occupied = 0;
        }

        public int At(DateTime at)
        {
            // Half-open intervals: a return at 10:00 frees a unit for a 10:00 pickup.
            while (_active.TryPeek(out var quantity, out var end) && end <= at)
            {
                _active.Dequeue();
                _occupied -= quantity;
            }
            return (int)Math.Min(int.MaxValue, _occupied);
        }

        public int Add(Allocation interval)
        {
            At(interval.StartDateUtc);
            _active.Enqueue(interval.Quantity, interval.EndDateUtc);
            _occupied += interval.Quantity;
            return (int)Math.Min(int.MaxValue, _occupied);
        }
    }

    private static IQueryable<Allocation> Allocations(
        ApplicationDbContext db, IQueryable<ProductCapacity> products, DateTime startUtc, DateTime endUtc, DateTime nowUtc,
        Guid? excludeRentalId = null, Guid[]? excludeHoldIds = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(endUtc, startUtc);
        // Actual possession may start early and outlast the promised return. An
        // overdue, unreturned item is still unavailable now. Keep later bookings
        // possible, then verify physical possession again when equipment is issued.
        var throughNow = nowUtc.AddTicks(TimeSpan.TicksPerMicrosecond);
        var blockingRentals = db.Rentals.IgnoreQueryFilters().WhereInventoryBlocking()
            .Where(r => (r.StartDateUtc < endUtc || r.IssuedAtUtc < endUtc)
                && (r.EndDateUtc > startUtc || (r.IssuedAtUtc != null && startUtc <= nowUtc)));
        if (excludeRentalId.HasValue)
            blockingRentals = blockingRentals.Where(rental => rental.Id != excludeRentalId.Value);

        var rentals = db.RentalItems.IgnoreQueryFilters()
            .Join(blockingRentals, item => item.RentalId, rental => rental.Id,
                (item, rental) => new
                {
                    item.ProductId,
                    rental.TenantId,
                    StartDateUtc = rental.IssuedAtUtc.HasValue && rental.IssuedAtUtc.Value < rental.StartDateUtc
                        ? rental.IssuedAtUtc.Value : rental.StartDateUtc,
                    EndDateUtc = rental.IssuedAtUtc != null && rental.EndDateUtc <= nowUtc ? throughNow : rental.EndDateUtc,
                    item.Quantity
                });
        var holds = db.ReservationHolds.IgnoreQueryFilters()
            .Where(h => h.ExpiresAtUtc > nowUtc && h.StartDateUtc < endUtc && h.EndDateUtc > startUtc);
        if (excludeHoldIds is { Length: > 0 })
            holds = holds.Where(h => !excludeHoldIds.Contains(h.Id));

        // Scope both branches before UNION ALL. For a single SKU the database can
        // use the product indexes without first combining unrelated allocations.
        var rented = rentals.Join(products,
            i => new { i.TenantId, i.ProductId }, p => new { p.TenantId, ProductId = p.Id },
            (i, p) => new { i.ProductId, i.StartDateUtc, i.EndDateUtc, i.Quantity, p.AvailableQuantity });
        var held = holds.Join(products,
            h => new { h.TenantId, h.ProductId }, p => new { p.TenantId, ProductId = p.Id },
            (h, p) => new { h.ProductId, h.StartDateUtc, h.EndDateUtc, h.Quantity, p.AvailableQuantity });
        return rented.Concat(held)
            .Where(i => i.Quantity > 0 && i.EndDateUtc > i.StartDateUtc)
            .OrderBy(i => i.ProductId)
            .ThenBy(i => i.StartDateUtc)
            .Select(i => new Allocation(i.ProductId, i.StartDateUtc, i.EndDateUtc, i.Quantity, i.AvailableQuantity));
    }
}
