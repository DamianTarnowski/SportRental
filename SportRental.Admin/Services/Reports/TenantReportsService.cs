using Microsoft.EntityFrameworkCore;
using SportRental.Admin.Services.Time;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;
using SportRental.Infrastructure.Tenancy;
using SportRental.Shared.Time;

namespace SportRental.Admin.Services.Reports;

public sealed class TenantReportResult
{
    public int TotalRentals { get; init; }
    public int BillableRentals { get; init; }
    public decimal TotalRevenue { get; init; }
    public int UniqueCustomers { get; init; }
    public decimal AverageRentalValue { get; init; }
    public double AvgRentalDays { get; init; }
    public string TopCategory { get; init; } = "—";
    public decimal TopCategoryRevenue { get; init; }
    public double TopCategoryShare { get; init; }
    public double ConversionRate { get; init; }
    public double CancellationRate { get; init; }
    public int IdleProductsCount { get; init; }
    public double AvgRating { get; init; }
    public int RatingCount { get; init; }
    public string PeakDayOfWeek { get; init; } = "—";
    public decimal PeakDayRevenue { get; init; }
    public int NewCustomers { get; init; }
    public int ReturningCustomers { get; init; }
    public string[] TimeLabels { get; init; } = [];
    public double[] DailyRentalCounts { get; init; } = [];
    public double[] DailyRevenues { get; init; } = [];
    public Dictionary<RentalStatus, int> StatusDistribution { get; init; } = new();
    public List<TopProductReportRow> TopProducts { get; init; } = [];
    public List<TopCustomerReportRow> TopCustomers { get; init; } = [];
    public List<ProductUtilizationReportRow> ProductUtilization { get; init; } = [];
    /// <summary>Sprzedaż towarów liczona osobno od przychodu z wynajmu, bez anulowanych i zwróconych zamówień.</summary>
    public int GoodsOrders { get; init; }
    public decimal GoodsRevenue { get; init; }
    public List<TopGoodsReportRow> TopGoods { get; init; } = [];
}

public sealed record TopProductReportRow(string ProductName, int RentalsCount, decimal Revenue);
public sealed record TopGoodsReportRow(string Name, int Quantity, decimal Revenue);
public sealed record TopCustomerReportRow(string CustomerName, int RentalsCount, decimal Revenue);
public sealed record ProductUtilizationReportRow(string ProductName, int DaysRented, double UtilizationPercent);

public sealed class TenantReportsService(IDbContextFactory<ApplicationDbContext> dbFactory)
{
    public async Task<TenantReportResult> GenerateAsync(
        Guid? tenantId,
        DateTime startLocalDate,
        DateTime endLocalDate,
        bool allowCrossTenant = false,
        CancellationToken ct = default)
    {
        if (endLocalDate.Date < startLocalDate.Date)
            (startLocalDate, endLocalDate) = (endLocalDate, startLocalDate);

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        if (tenantId.HasValue && tenantId.Value != Guid.Empty)
        {
            db.RequireTenant(tenantId.Value);
        }
        else if (allowCrossTenant)
        {
            db.EnableSystemCrossTenantAccess();
        }
        else
        {
            db.RequireTenant(tenantId);
        }

        var startUtc = PolishTimeZone.ToUtc(startLocalDate.Date);
        var endExclusiveUtc = PolishTimeZone.ToUtc(endLocalDate.Date.AddDays(1));
        var totalDaysInPeriod = Math.Max(1, (endLocalDate.Date - startLocalDate.Date).Days + 1);

        var allRentals = await db.Rentals
            .AsNoTracking()
            .Where(r => r.CreatedAtUtc >= startUtc && r.CreatedAtUtc < endExclusiveUtc)
            .Select(r => new
            {
                r.Id,
                r.CustomerId,
                r.Status,
                r.TotalAmount,
                r.CreatedAtUtc,
                r.StartDateUtc,
                r.EndDateUtc
            })
            .ToListAsync(ct);

        var billableRentals = allRentals
            .Where(r => r.Status != RentalStatus.Cancelled && r.Status != RentalStatus.Draft)
            .ToList();

        var totalRentals = allRentals.Count;
        var billableCount = billableRentals.Count;
        var totalRevenue = billableRentals.Sum(r => r.TotalAmount);
        var uniqueCustomers = billableRentals.Select(r => r.CustomerId).Distinct().Count();
        var averageRentalValue = billableCount > 0 ? totalRevenue / billableCount : 0m;

        //Pojedynczy JOIN RentalItems + Rentals + Products dla pozycji przychodowych w zadanym okresie (bez skorelowanych podzapytań)
        var periodItems = await db.RentalItems
            .AsNoTracking()
            .Join(
                db.Rentals.Where(r => r.CreatedAtUtc >= startUtc
                                      && r.CreatedAtUtc < endExclusiveUtc
                                      && r.Status != RentalStatus.Cancelled
                                      && r.Status != RentalStatus.Draft),
                ri => ri.RentalId,
                r => r.Id,
                (ri, r) => new { ri.ProductId, ri.RentalId, ri.Quantity, ri.Subtotal })
            .Join(
                db.Products,
                x => x.ProductId,
                p => p.Id,
                (x, p) => new
                {
                    x.ProductId,
                    x.RentalId,
                    x.Quantity,
                    x.Subtotal,
                    ProductName = p.Name,
                    Category = p.Category
                })
            .ToListAsync(ct);

        var topProductsReport = periodItems
            .GroupBy(x => new { x.ProductId, x.ProductName })
            .Select(g => new TopProductReportRow(
                g.Key.ProductName,
                g.Select(x => x.RentalId).Distinct().Count(),
                g.Sum(x => x.Subtotal)))
            .OrderByDescending(x => x.Revenue)
            .ThenByDescending(x => x.RentalsCount)
            .Take(10)
            .ToList();

        var topCustomersRaw = billableRentals
            .GroupBy(r => r.CustomerId)
            .Select(g => new
            {
                CustomerId = g.Key,
                RentalsCount = g.Count(),
                Revenue = g.Sum(x => x.TotalAmount)
            })
            .OrderByDescending(x => x.Revenue)
            .Take(10)
            .ToList();

        var customerIds = topCustomersRaw.Select(tc => tc.CustomerId).ToList();
        var customerNames = customerIds.Count > 0
            ? await db.Customers
                .AsNoTracking()
                .Where(c => customerIds.Contains(c.Id))
                .ToDictionaryAsync(c => c.Id, c => c.FullName, ct)
            : new Dictionary<Guid, string>();

        var topCustomersReport = topCustomersRaw
            .Select(tc => new TopCustomerReportRow(
                customerNames.GetValueOrDefault(tc.CustomerId) ?? "Nieznany",
                tc.RentalsCount,
                tc.Revenue))
            .ToList();

        var statusDistribution = allRentals
            .GroupBy(r => r.Status)
            .ToDictionary(g => g.Key, g => g.Count());

        // Obłożenie sprzętu w oknie [startUtc, endExclusiveUtc) z przycięciem dat do badanego okresu i uwzględnieniem AvailableQuantity
        var overlappingItems = await db.RentalItems
            .AsNoTracking()
            .Join(
                db.Rentals.Where(r => r.StartDateUtc < endExclusiveUtc
                                      && r.EndDateUtc > startUtc
                                      && r.Status != RentalStatus.Cancelled
                                      && r.Status != RentalStatus.Draft),
                ri => ri.RentalId,
                r => r.Id,
                (ri, r) => new { ri.ProductId, ri.Quantity, r.StartDateUtc, r.EndDateUtc })
            .Join(
                db.Products,
                x => x.ProductId,
                p => p.Id,
                (x, p) => new
                {
                    x.ProductId,
                    ProductName = p.Name,
                    AvailableQuantity = p.AvailableQuantity,
                    x.Quantity,
                    x.StartDateUtc,
                    x.EndDateUtc
                })
            .ToListAsync(ct);

        var productUtilizationReport = overlappingItems
            .GroupBy(x => new { x.ProductId, x.ProductName, x.AvailableQuantity })
            .Select(g =>
            {
                var unitDays = g.Sum(x =>
                {
                    var clippedStart = x.StartDateUtc < startUtc ? startUtc : x.StartDateUtc;
                    var clippedEnd = x.EndDateUtc > endExclusiveUtc ? endExclusiveUtc : x.EndDateUtc;
                    var spanDays = Math.Max(1.0, Math.Ceiling((clippedEnd - clippedStart).TotalDays));
                    return (int)Math.Round(spanDays) * Math.Max(1, x.Quantity);
                });
                var capacityDays = Math.Max(1, g.Key.AvailableQuantity) * totalDaysInPeriod;
                var pct = Math.Clamp((double)unitDays / capacityDays * 100.0, 0.0, 100.0);
                return new ProductUtilizationReportRow(g.Key.ProductName, unitDays, pct);
            })
            .OrderByDescending(x => x.UtilizationPercent)
            .ThenByDescending(x => x.DaysRented)
            .Take(10)
            .ToList();

        var dailyRentals = new List<double>();
        var dailyRevenue = new List<double>();
        var labels = new List<string>();

        for (var date = startLocalDate.Date; date <= endLocalDate.Date; date = date.AddDays(1))
        {
            var dayStart = PolishTimeZone.ToUtc(date);
            var dayEnd = PolishTimeZone.ToUtc(date.AddDays(1));

            var dayCount = allRentals.Count(r => r.CreatedAtUtc >= dayStart && r.CreatedAtUtc < dayEnd);
            var dayRev = billableRentals
                .Where(r => r.CreatedAtUtc >= dayStart && r.CreatedAtUtc < dayEnd)
                .Sum(r => (double)r.TotalAmount);

            dailyRentals.Add(dayCount);
            dailyRevenue.Add(dayRev);
            labels.Add(date.ToString("dd.MM"));
        }

        var completedRentals = billableRentals.Where(r => r.Status == RentalStatus.Completed).ToList();
        var avgRentalDays = completedRentals.Count > 0
            ? completedRentals.Average(r => Math.Max(0.1, (r.EndDateUtc - r.StartDateUtc).TotalDays))
            : 0.0;

        var categoryTotals = periodItems
            .GroupBy(x => string.IsNullOrWhiteSpace(x.Category) ? "Inne" : x.Category!)
            .Select(g => new { Cat = g.Key, Rev = g.Sum(x => x.Subtotal) })
            .OrderByDescending(x => x.Rev)
            .FirstOrDefault();

        var completedCount = allRentals.Count(r => r.Status == RentalStatus.Completed);
        var cancelledCount = allRentals.Count(r => r.Status == RentalStatus.Cancelled);
        var conversionRate = totalRentals > 0 ? (double)completedCount / totalRentals * 100.0 : 0.0;
        var cancellationRate = totalRentals > 0 ? (double)cancelledCount / totalRentals * 100.0 : 0.0;

        var rentedProductIds = overlappingItems.Select(x => x.ProductId).Distinct().ToHashSet();
        var totalActiveProducts = await db.Products
            .AsNoTracking()
            .CountAsync(p => p.IsActive && !p.IsDeleted, ct);
        var idleProductsCount = Math.Max(0, totalActiveProducts - rentedProductIds.Count);

        var reviewsInPeriod = await db.RentalReviews
            .AsNoTracking()
            .Where(rev => rev.CreatedAtUtc >= startUtc && rev.CreatedAtUtc < endExclusiveUtc)
            .Select(rev => new { rev.QualityScore, rev.PriceScore, rev.ServiceScore })
            .ToListAsync(ct);
        var avgRating = reviewsInPeriod.Count > 0
            ? reviewsInPeriod.Average(r => (r.QualityScore + r.PriceScore + r.ServiceScore) / 3.0)
            : 0.0;

        var revenueByDayOfWeek = billableRentals
            .GroupBy(r => r.CreatedAtUtc.ToPolishTime().DayOfWeek)
            .Select(g => new { Day = g.Key, Rev = g.Sum(x => x.TotalAmount) })
            .Where(x => x.Rev > 0m)
            .OrderByDescending(x => x.Rev)
            .FirstOrDefault();

        var peakDayName = revenueByDayOfWeek == null ? "—" : revenueByDayOfWeek.Day switch
        {
            DayOfWeek.Monday => "Poniedziałek",
            DayOfWeek.Tuesday => "Wtorek",
            DayOfWeek.Wednesday => "Środa",
            DayOfWeek.Thursday => "Czwartek",
            DayOfWeek.Friday => "Piątek",
            DayOfWeek.Saturday => "Sobota",
            DayOfWeek.Sunday => "Niedziela",
            _ => "—"
        };

        var billableCustomerIds = billableRentals.Select(r => r.CustomerId).Distinct().ToList();
        var newCustomers = 0;
        if (billableCustomerIds.Count > 0)
        {
            var customerFirstRentalDates = await db.Rentals
                .AsNoTracking()
                .Where(r => billableCustomerIds.Contains(r.CustomerId)
                            && r.Status != RentalStatus.Cancelled
                            && r.Status != RentalStatus.Draft)
                .GroupBy(r => r.CustomerId)
                .Select(g => new { CustomerId = g.Key, FirstRental = g.Min(r => r.CreatedAtUtc) })
                .ToListAsync(ct);
            newCustomers = customerFirstRentalDates.Count(c => c.FirstRental >= startUtc);
        }
        var returningCustomers = Math.Max(0, uniqueCustomers - newCustomers);

        var sales = db.SaleOrders.AsNoTracking().Where(o => o.CreatedAtUtc >= startUtc && o.CreatedAtUtc < endExclusiveUtc &&
            o.Status != SaleOrderStatus.Cancelled && o.Status != SaleOrderStatus.Refunded);
        var goodsTotals = await sales.GroupBy(_ => 1).Select(g => new { Count = g.Count(), Revenue = g.Sum(o => o.TotalAmount) }).FirstOrDefaultAsync(ct);
        var goodsLines = await sales.SelectMany(o => o.Lines).Select(l => new { l.SaleProductId, l.Name, l.Quantity, l.Subtotal }).ToListAsync(ct);

        return new TenantReportResult
        {
            GoodsOrders = goodsTotals?.Count ?? 0,
            GoodsRevenue = goodsTotals?.Revenue ?? 0m,
            TopGoods = [.. goodsLines.GroupBy(l => l.SaleProductId)
                .Select(g => new TopGoodsReportRow(g.First().Name, g.Sum(l => l.Quantity), g.Sum(l => l.Subtotal)))
                .OrderByDescending(row => row.Revenue).ThenBy(row => row.Name, StringComparer.CurrentCulture).Take(10)],
            TotalRentals = totalRentals,
            BillableRentals = billableCount,
            TotalRevenue = totalRevenue,
            UniqueCustomers = uniqueCustomers,
            AverageRentalValue = averageRentalValue,
            AvgRentalDays = avgRentalDays,
            TopCategory = categoryTotals?.Cat ?? "—",
            TopCategoryRevenue = categoryTotals?.Rev ?? 0m,
            TopCategoryShare = totalRevenue > 0m && categoryTotals != null
                ? Math.Clamp((double)(categoryTotals.Rev / totalRevenue) * 100.0, 0.0, 100.0)
                : 0.0,
            ConversionRate = conversionRate,
            CancellationRate = cancellationRate,
            IdleProductsCount = idleProductsCount,
            AvgRating = avgRating,
            RatingCount = reviewsInPeriod.Count,
            PeakDayOfWeek = peakDayName,
            PeakDayRevenue = revenueByDayOfWeek?.Rev ?? 0m,
            NewCustomers = newCustomers,
            ReturningCustomers = returningCustomers,
            TimeLabels = labels.ToArray(),
            DailyRentalCounts = dailyRentals.ToArray(),
            DailyRevenues = dailyRevenue.ToArray(),
            StatusDistribution = statusDistribution,
            TopProducts = topProductsReport,
            TopCustomers = topCustomersReport,
            ProductUtilization = productUtilizationReport
        };
    }
}
