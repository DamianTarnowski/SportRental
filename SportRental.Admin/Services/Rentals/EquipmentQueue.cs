using System.Data;
using Microsoft.EntityFrameworkCore;
using SportRental.Admin.Services.Guards;
using SportRental.Admin.Services.Search;
using SportRental.Admin.Services.Time;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;

namespace SportRental.Admin.Services.Rentals;

internal closed record class EquipmentQueue(int Index, string Action)
{
    internal sealed record Issues() : EquipmentQueue(0, "issue");
    internal sealed record Returns() : EquipmentQueue(1, "return");
    internal sealed record History() : EquipmentQueue(2, "history");

    internal static EquipmentQueue FromAction(string? action) => action?.ToLowerInvariant() switch
    {
        "return" => new Returns(),
        "history" => new History(),
        _ => new Issues()
    };

    internal static EquipmentQueue FromIndex(int index) => index switch
    {
        1 => new Returns(),
        2 => new History(),
        _ => new Issues()
    };
}

internal sealed record EquipmentPage(
    EquipmentQueue Queue, List<Rental> Rows, int Number, int Total, int ReadyToIssue,
    int ToReturn, string? ProductName, DateTime MeasuredAtUtc)
{
    internal const int Size = 20;
    internal int Pages => PageCount(Total);
    internal static int PageCount(int total) => Math.Max(1, (int)Math.Ceiling((double)total / Size));
}

/// <summary>Filter every queue first, then hydrate only the current page with customer and equipment details.</summary>
internal sealed record EquipmentQuery(EquipmentQueue Queue, Guid? RentalId, Guid? ProductId, string? Search)
{
    public async Task<EquipmentPage> ReadAsync(
        ApplicationDbContext db, Guid shopId, int page, DateTime nowUtc, CancellationToken ct = default)
    {
        db.RequireTenant(shopId);
        await using var snapshot = db.Database.IsRelational()
            ? await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct) : null;

        var scope = db.Rentals.AsNoTracking().Where(r => r.TenantId == shopId);
        if (RentalId is { } id)
            scope = scope.Where(r => r.Id == id);
        string? productName = null;
        if (ProductId is { } productId)
        {
            productName = await db.Products.AsNoTracking().Where(p => p.Id == productId)
                .Select(p => p.Name).SingleOrDefaultAsync(ct);
            scope = scope.Where(r => r.Items.Any(i => i.ProductId == productId));
        }
        if (!string.IsNullOrWhiteSpace(Search))
            scope = RentalSearch.MatchText(scope, Search);

        var issues = scope
            .Where(r => (r.Status == RentalStatus.Confirmed || r.Status == RentalStatus.Pending)
                && r.IssuedAtUtc == null && r.ReturnedAtUtc == null)
            .Select(RentalCredit.Projection)
            .Select(s => new
            {
                Rental = s.Booking,
                Ready = s.Booking.PendingRefund == null && s.Booking.ContractUrl != null &&
                    s.Booking.ContractUrl != "" && s.Amount >= s.Booking.TotalAmount
            });
        var returns = scope.Where(r => r.Status == RentalStatus.Active &&
            r.IssuedAtUtc != null && r.ReturnedAtUtc == null);

        var issueCounts = await issues.GroupBy(_ => 1)
            .Select(g => new { Ready = g.Count(s => s.Ready), Total = g.Count() })
            .SingleOrDefaultAsync(ct);
        var returnCount = await returns.CountAsync(ct);

        // A reservation created last season can still have been returned this morning.
        // Include today and the preceding 29 local calendar days, also across DST.
        var since = PolishTimeZone.ToUtc(PolishTimeZone.FromUtc(nowUtc).Date.AddDays(-29));
        var history = scope.Where(r => (r.ReturnedAtUtc ?? r.IssuedAtUtc) >= since &&
            (r.ReturnedAtUtc ?? r.IssuedAtUtc) <= nowUtc);

        (IQueryable<Rental> Ordered, int Total) selection = Queue switch
        {
            EquipmentQueue.Issues => (issues.OrderByDescending(s => s.Ready)
                .ThenBy(s => s.Rental.StartDateUtc).ThenBy(s => s.Rental.Id)
                .Select(s => s.Rental), issueCounts?.Total ?? 0),
            EquipmentQueue.Returns => (returns.OrderBy(r => r.EndDateUtc).ThenBy(r => r.Id), returnCount),
            EquipmentQueue.History => (history.OrderByDescending(r => r.ReturnedAtUtc ?? r.IssuedAtUtc)
                .ThenBy(r => r.Id), await history.CountAsync(ct))
        };

        var number = Math.Clamp(page, 1, EquipmentPage.PageCount(selection.Total));
        List<Rental> rows = selection.Total == 0 ? [] : await selection.Ordered
            .Skip((number - 1) * EquipmentPage.Size).Take(EquipmentPage.Size)
            .Include(r => r.Customer)
            .Include(r => r.Items).ThenInclude(i => i.Product)
            .ToListAsync(ct);
        ct.ThrowIfCancellationRequested();
        if (snapshot is not null)
            await snapshot.CommitAsync(CancellationToken.None);
        return new EquipmentPage(Queue, rows, number, selection.Total, issueCounts?.Ready ?? 0, returnCount, productName, nowUtc);
    }
}
