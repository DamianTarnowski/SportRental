using Microsoft.EntityFrameworkCore;
using SportRental.Admin.Services.Guards;
using SportRental.Admin.Services.Time;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;

namespace SportRental.Admin.Services.Reports;

public sealed record PaymentOverview(
    int UnpaidRentals = 0, decimal DueToday = 0m, int DueTodayCount = 0,
    decimal Overdue = 0m, int OverdueCount = 0, decimal PaidToday = 0m, int ReceiptsToday = 0, decimal PaidThisMonth = 0m);

internal closed record class PaymentWindow(string Label)
{
    internal sealed record DueToday() : PaymentWindow("Do zapłaty dziś");
    internal sealed record Overdue() : PaymentWindow("Zaległe należności");
    internal sealed record Today() : PaymentWindow("Wpływy dzisiaj");
    internal sealed record Month() : PaymentWindow("Wpływy w tym miesiącu");
    internal sealed record Plan() : PaymentWindow("Wartość umów z odbiorem dzisiaj");

    internal static PaymentWindow? Parse(string? key) => key switch
    {
        "due-today" => new DueToday(),
        "overdue" => new Overdue(),
        "paid-today" => new Today(),
        "month" => new Month(),
        "plan" => new Plan(),
        _ => null
    };
}

/// <summary>
/// The same Warsaw windows and receipt allocation drive both dashboards.
/// Only a selected drill-down retains rental IDs and their contributions.
/// </summary>
internal sealed record RentalCashFlow(PaymentOverview Totals, Dictionary<Guid, decimal> Contributions)
{
    internal static async Task<RentalCashFlow> ReadAsync(
        ApplicationDbContext db, DateTime nowUtc, PaymentWindow? window, CancellationToken ct = default)
    {
        var today = PolishTimeZone.FromUtc(nowUtc).Date;
        var startUtc = PolishTimeZone.ToUtc(today);
        var tomorrowUtc = PolishTimeZone.ToUtc(today.AddDays(1));
        var month = new DateTime(today.Year, today.Month, 1);
        var monthStartUtc = PolishTimeZone.ToUtc(month);
        var nextMonthUtc = PolishTimeZone.ToUtc(month.AddMonths(1));

        var creditedVouchers = await db.VoucherRedemptions.AsNoTracking()
            .Where(v => (v.RedeemedAtUtc >= monthStartUtc && v.RedeemedAtUtc < nextMonthUtc)
                || db.Rentals.Any(r => r.Id == v.RentalId && r.TenantId == v.TenantId
                    && r.MarketplaceOrderId != null && r.PaidAtUtc >= monthStartUtc && r.PaidAtUtc < nextMonthUtc))
            .OrderBy(v => v.RedeemedAtUtc).ThenBy(v => v.Id)
            .Select(v => new { v.TenantId, v.RentalId, v.Amount, v.RedeemedAtUtc })
            .ToListAsync(ct);
        var vouchers = creditedVouchers.ToLookup(
            v => (v.TenantId, v.RentalId), v => new VoucherCredit(v.Amount, v.RedeemedAtUtc));
        var withVouchers = creditedVouchers.Select(v => v.RentalId).Distinct().ToArray();
        var candidates = db.Rentals.AsNoTracking()
            .Where(r => r.Status != RentalStatus.Cancelled && r.Status != RentalStatus.Draft
                && ((r.PaidAtUtc >= monthStartUtc && r.PaidAtUtc < nextMonthUtc)
                    || (r.DepositPaidAtUtc >= monthStartUtc && r.DepositPaidAtUtc < nextMonthUtc)
                    || (r.MarketplaceOrderId != null && withVouchers.Contains(r.Id))
                    || (r.StartDateUtc >= startUtc && r.StartDateUtc < tomorrowUtc)
                    || (r.Status != RentalStatus.Completed && (r.PaidAmount < r.TotalAmount
                        || r.DamageCharge > 0m
                        || (r.PaymentStatus != null && (r.PaymentStatus.Trim().ToLower() == "refunded"
                            || r.PaymentStatus.Trim().ToLower() == "depositrefunded"))))))
            .Select(r => new Rental
            {
                Id = r.Id, TenantId = r.TenantId, MarketplaceOrderId = r.MarketplaceOrderId,
                Status = r.Status, PaymentStatus = r.PaymentStatus,
                TotalAmount = r.TotalAmount, DepositAmount = r.DepositAmount, PaidAmount = r.PaidAmount,
                StartDateUtc = r.StartDateUtc, DepositPaidAtUtc = r.DepositPaidAtUtc, PaidAtUtc = r.PaidAtUtc,
                ReturnDepositRefund = r.ReturnDepositRefund, DamageCharge = r.DamageCharge,
                DepositAppliedToDamage = r.DepositAppliedToDamage, DamagePaidAmount = r.DamagePaidAmount
            });

        int unpaid = 0, dueCount = 0, lateCount = 0, receiptCount = 0;
        decimal totalDue = 0m, totalLate = 0m, totalToday = 0m, totalMonth = 0m;
        Dictionary<Guid, decimal> contributions = [];
        await foreach (var r in candidates.AsAsyncEnumerable().WithCancellation(ct))
        {
            if (!RentalGuards.IsRentalPaid(r) && r.Status is RentalStatus.Pending or RentalStatus.Confirmed or RentalStatus.Active)
                unpaid++;

            var outstanding = RentalGuards.GetOutstandingAmount(r);
            var startsToday = r.StartDateUtc >= startUtc && r.StartDateUtc < tomorrowUtc;
            var due = startsToday ? outstanding : 0m;
            var late = r.Status != RentalStatus.Completed && r.StartDateUtc < nowUtc ? outstanding : 0m;
            var credits = vouchers[(r.TenantId, r.Id)];
            var receipts = RentalReceipts.InWindow(r, startUtc, tomorrowUtc, credits);
            var received = receipts.Amount;
            var monthly = RentalReceipts.InWindow(r, monthStartUtc, nextMonthUtc, credits).Amount;
            if (due > 0m) dueCount++;
            if (late > 0m) lateCount++;
            receiptCount += receipts.Count;

            totalDue += due;
            totalLate += late;
            totalToday += received;
            totalMonth += monthly;

            var amount = window switch
            {
                PaymentWindow.DueToday => due,
                PaymentWindow.Overdue => late,
                PaymentWindow.Today => received,
                PaymentWindow.Month => monthly,
                PaymentWindow.Plan => startsToday ? r.TotalAmount : 0m,
                null => 0m
            };
            if (amount > 0m)
                contributions[r.Id] = amount;
        }

        return new RentalCashFlow(
            new PaymentOverview(unpaid, totalDue, dueCount, totalLate, lateCount, totalToday, receiptCount, totalMonth),
            contributions);
    }
}
