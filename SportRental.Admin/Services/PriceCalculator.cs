using Microsoft.EntityFrameworkCore;
using SportRental.Admin.Services.Time;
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
            .Where(r => r.ProductId == productId && r.IsActive
                       && r.FromDate <= day && r.ToDate >= day)
            .OrderByDescending(r => r.Priority)
            .ThenByDescending(r => r.CreatedAtUtc)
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
            .Select(p => new { p.DailyPrice })
            .FirstOrDefaultAsync(ct);
        if (product == null) return 0m;

        var startLocal = PolishTimeZone.FromUtc(startUtc);
        var endLocal = PolishTimeZone.FromUtc(endUtc);
        var rentalDays = Math.Max(1, (int)Math.Ceiling((endLocal - startLocal).TotalDays));
        var firstDay = DateOnly.FromDateTime(startLocal);
        var lastDay = firstDay.AddDays(rentalDays - 1);

        var rules = await db.PriceRules
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(r => r.ProductId == productId && r.IsActive
                       && r.FromDate <= lastDay && r.ToDate >= firstDay)
            .ToListAsync(ct);

        return CalculateDailySubtotal(product.DailyPrice, quantity, firstDay, rentalDays, rules);
    }

    public static decimal CalculateDailySubtotal(
        decimal baseDailyPrice,
        int quantity,
        DateOnly firstDay,
        int rentalDays,
        IEnumerable<PriceRule> productRules)
    {
        if (quantity <= 0 || rentalDays <= 0)
            return 0m;

        var rulesList = productRules as IReadOnlyList<PriceRule> ?? productRules.ToList();
        decimal perUnitTotal = 0m;
        for (var offset = 0; offset < rentalDays; offset++)
        {
            var day = firstDay.AddDays(offset);
            var dayRule = rulesList
                .Where(r => r.IsActive && r.FromDate <= day && r.ToDate >= day)
                .OrderByDescending(r => r.Priority)
                .ThenByDescending(r => r.CreatedAtUtc)
                .FirstOrDefault();
            perUnitTotal += ResolveDailyPrice(baseDailyPrice, dayRule);
        }

        return Math.Round(perUnitTotal * quantity, 2, MidpointRounding.AwayFromZero);
    }

    public static decimal CalculateEffectiveDailyPrice(
        decimal baseDailyPrice,
        DateOnly firstDay,
        int rentalDays,
        IEnumerable<PriceRule> productRules)
    {
        if (rentalDays <= 0)
            return baseDailyPrice;

        var unitSubtotal = CalculateDailySubtotal(baseDailyPrice, 1, firstDay, rentalDays, productRules);
        return Math.Round(unitSubtotal / rentalDays, 2, MidpointRounding.AwayFromZero);
    }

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
