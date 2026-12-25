using Microsoft.EntityFrameworkCore;
using SportRental.Admin.Services.Guards;
using SportRental.Admin.Services.Reports;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;

namespace SportRental.Admin.Services.Search;

internal closed record class PaymentSelection
{
    internal sealed record All : PaymentSelection;
    internal sealed record Pending : PaymentSelection;
    internal sealed record Overdue : PaymentSelection;
    internal sealed record Paid : PaymentSelection;
    internal sealed record Cancelled : PaymentSelection;
    internal sealed record Refunds : PaymentSelection;
    internal sealed record Damages : PaymentSelection;
}

public sealed record PaymentCounts(int All = 0, int Pending = 0, int Overdue = 0, int Paid = 0, int Cancelled = 0,
    int Refunds = 0, int Damages = 0);

internal sealed record RegisterEntry(Rental Rental, string CustomerName, bool Overdue, decimal? Contribution, decimal VoucherAmount);

internal sealed record PaymentRegisterPage(
    PaymentOverview Overview, PaymentCounts Counts, List<RegisterEntry> Entries,
    int Number, int Total, decimal? WindowAmount)
{
    internal const int Size = 24;
    internal static int Pages(int count) => Math.Max(1, (int)Math.Ceiling((double)count / Size));
}

/// <summary>Search and compute status counts before selecting the displayed page.</summary>
internal static class PaymentRegister
{
    internal static async Task<PaymentRegisterPage> ReadAsync(
        ApplicationDbContext db, PaymentSelection selection, PaymentWindow? window, string? search, int page,
        DateTime nowUtc, PaymentOverview? knownOverview = null, CancellationToken ct = default)
    {
        var flow = window is not null || knownOverview is null
            ? await RentalCashFlow.ReadAsync(db, nowUtc, window, ct)
            : new RentalCashFlow(knownOverview, []);
        var source = db.Rentals.AsNoTracking().Where(r => r.Status != RentalStatus.Draft);
        if (window is not null)
        {
            var ids = flow.Contributions.Keys.ToArray();
            source = source.Where(r => ids.Contains(r.Id));
        }
        if (!string.IsNullOrWhiteSpace(search))
        {
            var bookings = RentalSearch.MatchText(source, search).Select(r => r.Id);
            var pattern = $"%{SearchService.EscapeLikePattern(search.Trim())}%";
            var invoices = db.Invoices.AsNoTracking().Where(i => i.Status != InvoiceStatus.Cancelled &&
                (EF.Functions.ILike(i.Number, pattern, "\\") ||
                    (i.KsefNumber != null && EF.Functions.ILike(i.KsefNumber, pattern, "\\"))));
            source = source.Where(r => bookings.Contains(r.Id)
                || invoices.Any(i => i.TenantId == r.TenantId && i.RentalId == r.Id));
        }

        var flags = source.Select(RentalCredit.Projection)
            .Select(c => new
            {
                c.Booking,
                DamageDue = c.Booking.Status == RentalStatus.Completed && c.UncoveredDamage > 0m,
                Refunding = c.Booking.PendingRefund != null,
                Cancelled = c.Booking.Status == RentalStatus.Cancelled,
                Paid = c.Booking.Status != RentalStatus.Cancelled && c.Amount >= c.Booking.TotalAmount && c.UncoveredDamage == 0m,
                Overdue = (c.Amount < c.Booking.TotalAmount || c.UncoveredDamage > 0m) && c.Booking.StartDateUtc < nowUtc
                    && c.Booking.Status != RentalStatus.Cancelled && c.Booking.Status != RentalStatus.Completed
                    && c.Booking.Status != RentalStatus.Draft
            })
            .Select(c => new
            {
                c.Booking, c.Paid, c.Cancelled, c.Overdue, c.DamageDue, c.Refunding,
                Pending = !c.Paid && !c.Cancelled && !c.Overdue && c.Booking.Status != RentalStatus.Draft
            });

        var counts = await flags.GroupBy(_ => 1)
            .Select(g => new PaymentCounts(g.Count(), g.Count(x => x.Pending),
                g.Count(x => x.Overdue), g.Count(x => x.Paid), g.Count(x => x.Cancelled),
                g.Count(x => x.Refunding), g.Count(x => x.DamageDue)))
            .SingleOrDefaultAsync(ct) ?? new PaymentCounts();
        var (query, count) = selection switch
        {
            PaymentSelection.All => (flags, counts.All),
            PaymentSelection.Pending => (flags.Where(x => x.Pending), counts.Pending),
            PaymentSelection.Overdue => (flags.Where(x => x.Overdue), counts.Overdue),
            PaymentSelection.Paid => (flags.Where(x => x.Paid), counts.Paid),
            PaymentSelection.Refunds => (flags.Where(x => x.Refunding), counts.Refunds),
            PaymentSelection.Damages => (flags.Where(x => x.DamageDue), counts.Damages),
            PaymentSelection.Cancelled => (flags.Where(x => x.Cancelled), counts.Cancelled)
        };
        var number = Math.Clamp(page, 1, PaymentRegisterPage.Pages(count));
        var pageRows = await query.OrderByDescending(x => x.Booking.CreatedAtUtc).ThenBy(x => x.Booking.Id)
            .Skip((number - 1) * PaymentRegisterPage.Size).Take(PaymentRegisterPage.Size)
            .Select(x => new
            {
                x.Booking,
                Customer = x.Booking.Customer != null ? x.Booking.Customer.FullName : "—",
                Voucher = db.VoucherRedemptions
                    .Where(v => v.TenantId == x.Booking.TenantId && v.RentalId == x.Booking.Id)
                    .Sum(v => v.Amount),
                x.Overdue
            })
            .ToListAsync(ct);
        var entries = pageRows.Select(x => new RegisterEntry(
            x.Booking, x.Customer, x.Overdue, flow.Contributions.TryGetValue(x.Booking.Id, out var value) ? value : null,
            x.Voucher));
        return new PaymentRegisterPage(flow.Totals, counts, [.. entries], number, count,
            window is null ? null : flow.Contributions.Values.Sum());
    }
}
