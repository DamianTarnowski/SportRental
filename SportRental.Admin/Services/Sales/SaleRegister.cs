using Microsoft.EntityFrameworkCore;
using SportRental.Admin.Services.Search;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;

namespace SportRental.Admin.Services.Sales;

public closed record class SaleFilter
{
    public sealed record All : SaleFilter;
    public sealed record ToDo : SaleFilter;
    public sealed record Shipped : SaleFilter;
    public sealed record Done : SaleFilter;
    public sealed record Returns : SaleFilter;
}

public sealed record SaleCounts(int All = 0, int ToDo = 0, int Shipped = 0, int Done = 0, int Returns = 0);

public sealed record SaleInvoice(Guid Id, string Number, KsefSubmissionStatus Ksef, string? KsefNumber, string? KsefError);

public sealed record SaleRow(SaleOrder Order, SaleInvoice? Invoice);

public sealed record SaleRegisterPage(IReadOnlyList<SaleRow> Rows, SaleCounts Counts, int Page, int Total)
{
    public const int Size = 20;
    public int Pages => Math.Max(1, (int)Math.Ceiling((double)Total / Size));
}

/// <summary>Lista zamówień towarów dla obsługi.</summary>
internal static class SaleRegister
{
    internal static IQueryable<SaleOrder> Match(IQueryable<SaleOrder> source, string? search)
    {
        if (!string.IsNullOrWhiteSpace(search))
        {
            var pattern = PolishSearch.Pattern(search);
            return source.Where(o => EF.Functions.Like(PolishSearch.Plain(o.Number), pattern, "\\")
                || (o.BuyerName != null && EF.Functions.Like(PolishSearch.Plain(o.BuyerName), pattern, "\\"))
                || (o.BuyerCompanyName != null && EF.Functions.Like(PolishSearch.Plain(o.BuyerCompanyName), pattern, "\\"))
                || (o.BuyerNip != null && EF.Functions.Like(o.BuyerNip, pattern, "\\"))
                || (o.BuyerEmail != null && EF.Functions.Like(PolishSearch.Plain(o.BuyerEmail), pattern, "\\"))
                || (o.TrackingNumber != null && EF.Functions.Like(PolishSearch.Plain(o.TrackingNumber), pattern, "\\"))
                || o.Lines.Any(l => EF.Functions.Like(PolishSearch.Plain(l.Name), pattern, "\\")));
        }
        return source;
    }

    internal static async Task<SaleRegisterPage> ReadAsync(ApplicationDbContext db, SaleFilter filter, string? search, int page, CancellationToken ct)
    {
        var source = Match(db.SaleOrders.AsNoTracking(), search);
        var counts = await source.GroupBy(_ => 1).Select(g => new SaleCounts(g.Count(),
            g.Count(o => o.Status == SaleOrderStatus.Paid || o.Status == SaleOrderStatus.Ready),
            g.Count(o => o.Status == SaleOrderStatus.Shipped),
            g.Count(o => o.Status == SaleOrderStatus.Completed),
            g.Count(o => o.Status == SaleOrderStatus.Cancelled || o.Status == SaleOrderStatus.Refunded))).SingleOrDefaultAsync(ct) ?? new();
        var (query, total) = filter switch
        {
            SaleFilter.All => (source, counts.All),
            SaleFilter.ToDo => (source.Where(o => o.Status == SaleOrderStatus.Paid || o.Status == SaleOrderStatus.Ready), counts.ToDo),
            SaleFilter.Shipped => (source.Where(o => o.Status == SaleOrderStatus.Shipped), counts.Shipped),
            SaleFilter.Done => (source.Where(o => o.Status == SaleOrderStatus.Completed), counts.Done),
            SaleFilter.Returns => (source.Where(o => o.Status == SaleOrderStatus.Cancelled || o.Status == SaleOrderStatus.Refunded), counts.Returns)
        };
        var number = Math.Clamp(page, 1, new SaleRegisterPage([], counts, 1, total).Pages);
        var orders = await query.Include(o => o.Lines).OrderByDescending(o => o.CreatedAtUtc).ThenBy(o => o.Id)
            .Skip((number - 1) * SaleRegisterPage.Size).Take(SaleRegisterPage.Size).AsSplitQuery().ToListAsync(ct);
        var ids = orders.Select(o => (Guid?)o.Id).ToList();
        var invoices = await db.Invoices.AsNoTracking().Where(i => ids.Contains(i.SaleOrderId) && i.Status != InvoiceStatus.Cancelled)
            .Select(i => new { i.SaleOrderId, Invoice = new SaleInvoice(i.Id, i.Number, i.KsefStatus, i.KsefNumber, i.KsefLastError) }).ToListAsync(ct);
        return new([.. orders.Select(order => new SaleRow(order, invoices.FirstOrDefault(i => i.SaleOrderId == order.Id)?.Invoice))], counts, number, total);
    }
}
