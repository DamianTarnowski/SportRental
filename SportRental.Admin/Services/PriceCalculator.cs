using Microsoft.EntityFrameworkCore;
using SportRental.Admin.Services.Time;
using SportRental.Shared.Time;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;

namespace SportRental.Admin.Services;

/// <summary>
/// Faza 8b — ceny sezonowe. Wybiera najwyższy priorytet AKTYWNY PriceRule per dzień,
/// fallback na Product.DailyPrice gdy brak rule. Liczy łączną kwotę w strefie Europe/Warsaw.
/// </summary>
public interface IPriceCalculator
{
    /// <summary>Cena dzienna produktu w konkretnym dniu (po zastosowaniu rule sezonowych).</summary>
    Task<decimal> CalculateDailyPriceAsync(Guid productId, DateOnly day, CancellationToken ct = default);

    /// <summary>Suma dni × cena (z uwzględnieniem zmiennych cen w okresie, strefa Europe/Warsaw).</summary>
    Task<decimal> CalculateRentalTotalAsync(Guid productId, int quantity, DateTime startUtc, DateTime endUtc, CancellationToken ct = default);
}

public sealed class PriceCalculator : IPriceCalculator
{
    private readonly IDbContextFactory<ApplicationDbContext> _dbFactory;

    public PriceCalculator(IDbContextFactory<ApplicationDbContext> dbFactory)
    {
        _dbFactory = dbFactory;
    }

    public async Task<decimal> CalculateDailyPriceAsync(Guid productId, DateOnly day, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        var product = await db.Products
            .IgnoreQueryFilters()
            .Where(p => p.Id == productId)
            .Select(p => new { p.DailyPrice, p.TenantId })
            .FirstOrDefaultAsync(ct);
        if (product == null) return 0m;

        var rule = await db.PriceRules
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(r => r.TenantId == product.TenantId && r.ProductId == productId && r.IsActive
                       && r.FromDate <= day && r.ToDate >= day)
            .OrderByDescending(r => r.Priority)
            .ThenByDescending(r => r.CreatedAtUtc)
            .ThenBy(r => r.Id)
            .FirstOrDefaultAsync(ct);

        return ResolveDailyPrice(product.DailyPrice, rule);
    }

    public async Task<decimal> CalculateRentalTotalAsync(Guid productId, int quantity, DateTime startUtc, DateTime endUtc, CancellationToken ct = default)
    {
        if (startUtc >= endUtc) return 0m;
        if (quantity <= 0) return 0m;

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var product = await db.Products
            .IgnoreQueryFilters()
            .Where(p => p.Id == productId)
            .Select(p => new { p.DailyPrice, p.TenantId })
            .FirstOrDefaultAsync(ct);
        if (product == null) return 0m;

        var startLocal = PolishTimeZone.FromUtc(startUtc);
        var rentalDays = PolishRentalTime.CalculateBillableDays(startUtc, endUtc);
        var firstDay = DateOnly.FromDateTime(startLocal);
        return await DailySubtotalAsync(db, product.TenantId, productId, product.DailyPrice, quantity,
            firstDay, rentalDays, ct);
    }

    internal static decimal HourlySubtotal(decimal rate, int hours) =>
        Math.Round(rate * hours, 2, MidpointRounding.AwayFromZero);

    internal static async Task<decimal> DailySubtotalAsync(ApplicationDbContext db, Guid tenantId, Guid productId,
        decimal dailyPrice, int quantity, DateOnly firstDay, int rentalDays, CancellationToken ct)
    {
        var lastDay = firstDay.AddDays(rentalDays - 1);

        var rules = await db.PriceRules
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(r => r.TenantId == tenantId && r.ProductId == productId && r.IsActive
                       && r.FromDate <= lastDay && r.ToDate >= firstDay)
            .ToListAsync(ct);

        return CalculateDailySubtotal(dailyPrice, quantity, firstDay, rentalDays, rules);
    }

    internal static (decimal EffectivePerDay, decimal Subtotal) QuoteDaily(
        decimal baseDailyPrice, int quantity, DateOnly firstDay, int rentalDays, IEnumerable<PriceRule> rules)
    {
        if (quantity <= 0 || rentalDays <= 0)
            return (baseDailyPrice, 0m);

        var perUnit = SumUnitRates(baseDailyPrice, firstDay, rentalDays, rules);
        var average = Math.Round(Math.Round(perUnit, 2, MidpointRounding.AwayFromZero) / rentalDays,
            2, MidpointRounding.AwayFromZero);
        return (average, Math.Round(perUnit * quantity, 2, MidpointRounding.AwayFromZero));
    }

    public static decimal CalculateDailySubtotal(
        decimal baseDailyPrice, int quantity, DateOnly firstDay, int rentalDays, IEnumerable<PriceRule> productRules)
    {
        if (quantity <= 0 || rentalDays <= 0)
            return 0m;

        var perUnit = SumUnitRates(baseDailyPrice, firstDay, rentalDays, productRules);
        return Math.Round(perUnit * quantity, 2, MidpointRounding.AwayFromZero);
    }

    public static decimal CalculateEffectiveDailyPrice(
        decimal baseDailyPrice, DateOnly firstDay, int rentalDays, IEnumerable<PriceRule> productRules) =>
        QuoteDaily(baseDailyPrice, 1, firstDay, rentalDays, productRules).EffectivePerDay;

    // A season can span months. Prices only change when a rule starts or the winning
    // rule expires. End dates in the rate card are inclusive, so use day numbers and
    // stop just after ToDate (also works on DateOnly.MaxValue).
    private static decimal SumUnitRates(
        decimal basePrice, DateOnly firstDay, int days, IEnumerable<PriceRule> rules)
    {
        if (rules.TryGetNonEnumeratedCount(out var count) && count == 0)
            return basePrice * days;

        var cursor = (long)firstDay.DayNumber;
        var until = cursor + days;
        if (days == 1)
        {
            PriceRule? best = null;
            foreach (var rule in rules)
            {
                if (rule.IsActive && rule.FromDate <= firstDay && rule.ToDate >= firstDay &&
                    (best is null || Rank(rule).CompareTo(Rank(best)) < 0))
                    best = rule;
            }
            return ResolveDailyPrice(basePrice, best);
        }

        var incoming = rules.Where(r => r.IsActive && r.FromDate <= r.ToDate
                && r.FromDate.DayNumber < until && r.ToDate >= firstDay)
            .OrderBy(r => r.FromDate).ToArray();
        if (incoming.Length == 0)
            return basePrice * days;

        var active = new PriorityQueue<PriceRule, (long, long, Guid)>(incoming.Length);
        decimal sum = 0m;
        var next = 0;
        while (cursor < until)
        {
            while (next < incoming.Length && incoming[next].FromDate.DayNumber <= cursor)
            {
                var rule = incoming[next++];
                active.Enqueue(rule, Rank(rule));
            }
            while (active.TryPeek(out var expired, out _) && expired.ToDate.DayNumber < cursor)
                active.Dequeue();

            var stop = next < incoming.Length ? incoming[next].FromDate.DayNumber : until;
            if (active.TryPeek(out var winner, out _))
                stop = Math.Min(stop, (long)winner.ToDate.DayNumber + 1);
            sum += (stop - cursor) * ResolveDailyPrice(basePrice, winner);
            cursor = stop;
        }
        return sum;
    }

    // Match the database order even when two rules were imported at the same instant.
    private static (long, long, Guid) Rank(PriceRule rule) =>
        (-(long)rule.Priority, -rule.CreatedAtUtc.Ticks, rule.Id);

    public static decimal ResolveDailyPrice(decimal basePrice, PriceRule? rule)
    {
        if (rule == null) return basePrice;

        var resolved = rule.Type switch
        {
            PriceRuleType.Multiplier => basePrice * rule.Value,
            PriceRuleType.FixedAdd => basePrice + rule.Value,
            PriceRuleType.FixedReplace => rule.Value,
            _ => basePrice
        };
        return Math.Max(0m, Math.Round(resolved, 2, MidpointRounding.AwayFromZero));
    }
}
