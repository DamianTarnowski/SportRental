using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using SportRental.Admin.Services;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;

namespace SportRental.Admin.Api;

public static partial class Endpoints
{
    private readonly record struct PricedId(Guid Id, decimal Amount);

    /// <summary>
    /// Merge seasonal offers with a slice of the ordinary price index. Only the
    /// requested page needs descriptions, image metadata and shop details.
    /// </summary>
    private static async Task<List<Listing>> PageByPeriodPriceAsync(
        ApplicationDbContext db, CatalogAvailability preview, IQueryable<Listing> catalog,
        IQueryable<Listing> available, IQueryable<Listing> unavailable, int availableCount,
        int skip, int take, bool descending, CancellationToken ct)
    {
        if (take == 0) return [];
        var count = Math.Clamp(availableCount - skip, 0, take);
        // Unavailable items have no quote. Put them last in either direction.
        var tail = unavailable.OrderBy(p => p.Name).ThenBy(p => p.Id);
        if (count == 0)
            return await tail.Skip(skip - availableCount).Take(take).ToListAsync(ct);

        var rates = preview.ActiveRates(db);
        List<PricedId> prices = [];
        await foreach (var (_, price) in SeasonalAmountsAsync(preview, available, rates, ct))
            prices.Add(price);
        if (prices.Count == 0)
        {
            // With a common duration and no seasonal changes, daily order is exact.
            var basic = descending ? available.OrderByDescending(p => p.DailyPrice) : available.OrderBy(p => p.DailyPrice);
            var plainPage = await basic.ThenBy(p => p.Id).Skip(skip).Take(count).ToListAsync(ct);
            if (count < take)
                plainPage.AddRange(await tail.Take(take - count).ToListAsync(ct));
            return plainPage;
        }

        // At most S seasonal products can precede an ordinary one. Ordinary
        // rows before skip - S always precede the page. Rows at or beyond
        // skip + count can never reach it, even if every seasonal price rises.
        var start = 0;
        if (prices.Count < availableCount)
        {
            start = Math.Max(0, skip - prices.Count);
            var plain = WithoutSeasonalPrices(available, rates);
            var ordered = descending ? plain.OrderByDescending(p => p.DailyPrice) : plain.OrderBy(p => p.DailyPrice);
            var regular = await ordered.ThenBy(p => p.Id)
                .Skip(start).Take(skip - start + count)
                .Select(p => new { p.Id, p.DailyPrice })
                .ToListAsync(ct);
            prices.AddRange(regular.Select(p => new PricedId(p.Id, preview.UnitTotal(p.DailyPrice, []))));
        }

        var ranked = descending ? prices.OrderByDescending(p => p.Amount) : prices.OrderBy(p => p.Amount);
        var page = ranked.ThenBy(p => p.Id).Skip(skip - start).Take(count).ToArray();
        var ids = page.Select(p => p.Id).ToList();
        if (count < take)
            ids.AddRange(await tail.Take(take - count).Select(p => p.Id).ToListAsync(ct));

        var selected = await catalog.Where(p => ids.Contains(p.Id)).ToDictionaryAsync(p => p.Id, ct);
        foreach (var offer in page)
            selected[offer.Id].PeriodPrice = offer.Amount;
        return [.. ids.Select(id => selected[id])];
    }

    private static IQueryable<Listing> WithoutSeasonalPrices(IQueryable<Listing> available, IQueryable<PriceRule> rates) =>
        available.Where(p => !rates.Any(r => r.ProductId == p.Id && r.TenantId == p.TenantId));

    private static async IAsyncEnumerable<(Guid TenantId, PricedId Price)> SeasonalAmountsAsync(
        CatalogAvailability preview, IQueryable<Listing> available, IQueryable<PriceRule> rates,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var changes = available.Join(rates, p => new { p.TenantId, ProductId = p.Id },
                r => new { r.TenantId, r.ProductId }, (p, rule) => new
                {
                    p.DailyPrice,
                    Rule = new PriceRule
                    {
                        Id = rule.Id, TenantId = rule.TenantId, ProductId = rule.ProductId,
                        FromDate = rule.FromDate, ToDate = rule.ToDate,
                        Type = rule.Type, Value = rule.Value, Priority = rule.Priority, IsActive = rule.IsActive,
                        CreatedAtUtc = rule.CreatedAtUtc
                    }
                })
            .OrderBy(row => row.Rule.ProductId);

        // Only one product's rules are retained at a time, even in a shop-wide sale.
        List<PriceRule> rules = [];
        decimal daily = 0;
        (Guid TenantId, PricedId Price) Quote() =>
            (rules[0].TenantId, new PricedId(rules[0].ProductId, preview.UnitTotal(daily, rules)));

        await foreach (var row in changes.AsAsyncEnumerable().WithCancellation(ct))
        {
            if (rules.Count != 0 && rules[0].ProductId != row.Rule.ProductId)
            {
                yield return Quote();
                rules.Clear();
            }
            daily = row.DailyPrice;
            rules.Add(row.Rule);
        }
        if (rules.Count != 0)
            yield return Quote();
    }
}
