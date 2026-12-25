using Microsoft.EntityFrameworkCore;
using SportRental.Admin.Services.Guards;
using SportRental.Admin.Services.Search;
using SportRental.Admin.Services.Time;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;

namespace SportRental.Admin.Services.Rentals;

internal closed record class RentalView(string? Label)
{
    internal sealed record All() : RentalView(Label: null);
    internal sealed record Single(Guid Id) : RentalView($"Wynajem #{Id.ToString("N")[..8].ToUpperInvariant()}");
    internal sealed record Unpaid() : RentalView("Nieopłacone wynajmy");
    internal sealed record ActiveNow() : RentalView("Aktywne wynajmy");
    internal sealed record NoContract() : RentalView("Wynajmy bez umowy");
    internal sealed record Late() : RentalView("Spóźnione zwroty");
    internal sealed record Pickups() : RentalView("Dzisiejsze wydania");
    internal sealed record Returns() : RentalView("Dzisiejsze zwroty");

    internal static RentalView Parse(string? id, string? view) =>
        !string.IsNullOrWhiteSpace(id) ? new Single(Guid.TryParse(id, out var key) ? key : Guid.Empty)
        : view switch
        {
            "unpaid" => new Unpaid(),
            "active" => new ActiveNow(),
            "no-contract" => new NoContract(),
            "late" => new Late(),
            "pickups" => new Pickups(),
            "returns" => new Returns(),
            _ => new All()
        };
}

internal sealed record RentalListPage(List<Rental> Rows, int Number, int Total)
{
    internal const int Size = 24;
    internal int Pages => PageCount(Total);
    internal static int PageCount(int count) => Math.Max(1, (int)Math.Ceiling((double)count / Size));
}

/// <summary>Apply all filters within a tenant before paging the heavy rental graphs.</summary>
internal sealed record RentalListQuery(RentalView View)
{
    public Guid? CustomerId { get; init; }
    public Guid? ProductId { get; init; }
    public string? Search { get; init; }
    public bool Active { get; init; } = true;
    public bool Completed { get; init; } = true;
    public bool Upcoming { get; init; } = true;
    public bool NeedsAttention { get; init; }

    internal async Task<RentalListPage> ReadAsync(
        ApplicationDbContext db, int requestedPage, DateTime nowUtc, CancellationToken ct = default)
    {
        var query = Filter(db.Rentals.AsNoTracking(), nowUtc);
        if (View is RentalView.Unpaid || (View is not RentalView.Single && NeedsAttention))
            query = await FilterByBalanceAsync(query, nowUtc, ct);

        var count = await query.CountAsync(ct);
        var page = Math.Clamp(requestedPage, 1, RentalListPage.PageCount(count));
        if (count == 0)
            return new RentalListPage([], 1, 0);

        var rows = await query.OrderByDescending(r => r.CreatedAtUtc).ThenBy(r => r.Id)
            .Skip((page - 1) * RentalListPage.Size).Take(RentalListPage.Size)
            .Include(r => r.Items)
            .Include(r => r.MarketplaceOrder)
            .ToListAsync(ct);
        return new RentalListPage(rows, page, count);
    }

    private IQueryable<Rental> Filter(IQueryable<Rental> query, DateTime nowUtc)
    {
        if (CustomerId is { } customerId)
            query = query.Where(r => r.CustomerId == customerId);
        if (ProductId is { } productId)
            query = query.Where(r => r.Items.Any(i => i.ProductId == productId));

        if (View is not RentalView.Single && (Active || Completed || Upcoming))
        {
            query = query.Where(r => (Active && r.Status == RentalStatus.Active)
                || (Completed && r.Status == RentalStatus.Completed)
                || (Upcoming && (r.Status == RentalStatus.Confirmed || r.Status == RentalStatus.Pending)));
        }

        if (View is not RentalView.Single && !string.IsNullOrWhiteSpace(Search))
            query = MatchText(query, Search.Trim());

        var today = PolishTimeZone.FromUtc(nowUtc).Date;
        var startUtc = PolishTimeZone.ToUtc(today);
        var tomorrowUtc = PolishTimeZone.ToUtc(today.AddDays(1));
        var open = query.Where(r => r.Status == RentalStatus.Active || r.Status == RentalStatus.Pending
            || r.Status == RentalStatus.Confirmed);
        var onCalendar = query.Where(r => r.Status != RentalStatus.Cancelled && r.Status != RentalStatus.Draft);

        return View switch
        {
            RentalView.All => query,
            RentalView.Single single => query.Where(r => r.Id == single.Id),
            RentalView.Unpaid => open,
            RentalView.ActiveNow => query.Where(r => r.Status == RentalStatus.Active && r.ReturnedAtUtc == null
                && r.StartDateUtc <= nowUtc && r.EndDateUtc > nowUtc),
            RentalView.NoContract => open.Where(r => r.ContractUrl == null || r.ContractUrl == ""),
            RentalView.Late => query.Where(r => r.Status == RentalStatus.Active && r.EndDateUtc < nowUtc && r.ReturnedAtUtc == null),
            RentalView.Pickups => onCalendar.Where(r => r.StartDateUtc >= startUtc && r.StartDateUtc < tomorrowUtc && r.IssuedAtUtc == null),
            RentalView.Returns => onCalendar.Where(r => r.EndDateUtc >= startUtc && r.EndDateUtc < tomorrowUtc && r.ReturnedAtUtc == null)
        };
    }

    private static IQueryable<Rental> MatchText(IQueryable<Rental> query, string term)
    {
        // The Contracts page prints UM/<Warsaw creation year>/<first six hex digits>.
        if (term.Split('/') is [var prefix, var yearText, var shortId]
            && prefix.Equals("UM", StringComparison.OrdinalIgnoreCase)
            && yearText.Length == 4 && int.TryParse(yearText, out var year) && year is > 1 and < 9999
            && shortId.Length is 6 or 8 && shortId.All(char.IsAsciiHexDigit))
        {
            var start = PolishTimeZone.ToUtc(new DateTime(year, 1, 1));
            var end = PolishTimeZone.ToUtc(new DateTime(year + 1, 1, 1));
            var key = shortId.ToLowerInvariant();
            return query.Where(r => r.CreatedAtUtc >= start && r.CreatedAtUtc < end && r.Id.ToString().StartsWith(key));
        }

        var pattern = $"%{SearchService.EscapeLikePattern(term)}%";
        var idPattern = term.StartsWith('#') && term.Length > 1
            ? $"%{SearchService.EscapeLikePattern(term[1..])}%" : pattern;

        return query.Where(r =>
            EF.Functions.ILike(r.Id.ToString(), idPattern, "\\")
            || (r.Notes != null && EF.Functions.ILike(r.Notes, pattern, "\\"))
            || (r.Customer != null && (EF.Functions.ILike(r.Customer.FullName, pattern, "\\")
                || (r.Customer.CompanyName != null && EF.Functions.ILike(r.Customer.CompanyName, pattern, "\\"))
                || (r.Customer.PhoneNumber != null && EF.Functions.ILike(r.Customer.PhoneNumber, pattern, "\\"))
                || (r.Customer.Email != null && EF.Functions.ILike(r.Customer.Email, pattern, "\\"))))
            || r.Items.Any(i => i.Product != null && (EF.Functions.ILike(i.Product.Name, pattern, "\\")
                || EF.Functions.ILike(i.Product.Sku, pattern, "\\"))));
    }

    private async Task<IQueryable<Rental>> FilterByBalanceAsync(
        IQueryable<Rental> query, DateTime nowUtc, CancellationToken ct)
    {
        // Older rows can have the payment recorded in the status alone. Evaluate
        // only the compact financial projection with the same guard as the dashboard.
        var candidates = query.Select(r => new Rental
        {
            Id = r.Id, Status = r.Status, PaidAmount = r.PaidAmount, TotalAmount = r.TotalAmount,
            PaymentStatus = r.PaymentStatus, PaidAtUtc = r.PaidAtUtc, ReturnDepositRefund = r.ReturnDepositRefund
        });
        var unpaid = new List<Guid>();
        await foreach (var rental in candidates.AsAsyncEnumerable().WithCancellation(ct))
        {
            if (!RentalGuards.IsRentalPaid(rental))
                unpaid.Add(rental.Id);
        }

        return View is RentalView.Unpaid
            ? query.Where(r => unpaid.Contains(r.Id))
            : query.Where(r => unpaid.Contains(r.Id) || r.ContractUrl == null || r.ContractUrl == ""
                || (r.Status == RentalStatus.Active && r.EndDateUtc < nowUtc && r.ReturnedAtUtc == null));
    }
}
