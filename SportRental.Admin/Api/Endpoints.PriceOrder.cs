using Microsoft.EntityFrameworkCore;
using SportRental.Admin.Services;
using SportRental.Infrastructure.Data;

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
        List<Guid> ids = [];
        var count = Math.Clamp(availableCount - skip, 0, take);
        if (count > 0)
        {
            var changes = await available.Join(preview.ActiveRates(db),
                    p => new { p.TenantId, ProductId = p.Id }, r => new { r.TenantId, r.ProductId },
                    (p, rule) => new { p.DailyPrice, Rule = rule })
                .ToArrayAsync(ct);
            preview.UseRates(changes.Select(row => row.Rule));
            var seasonal = changes.DistinctBy(row => row.Rule.ProductId)
                .Select(row => new PricedId(row.Rule.ProductId,
                    preview.Price(row.Rule.TenantId, row.Rule.ProductId, row.DailyPrice)))
                .ToArray();

            // At most S seasonal products can precede an ordinary one. Ordinary
            // rows before skip - S always precede the page. Rows at or beyond
            // skip + count can never reach it, even if every seasonal price rises.
            var start = Math.Max(0, skip - seasonal.Length);
            var plain = available;
            if (seasonal.Length > 0)
            {
                var adjustedIds = seasonal.Select(p => p.Id).ToArray();
                plain = plain.Where(p => !adjustedIds.Contains(p.Id));
            }
            var ordered = descending ? plain.OrderByDescending(p => p.DailyPrice) : plain.OrderBy(p => p.DailyPrice);
            var regular = await ordered.ThenBy(p => p.Id)
                .Skip(start).Take(skip - start + count)
                .Select(p => new { p.Id, p.DailyPrice })
                .ToListAsync(ct);
            var merged = seasonal.Concat(regular.Select(p => new PricedId(p.Id, preview.BasePrice(p.DailyPrice))));
            var ranked = descending ? merged.OrderByDescending(p => p.Amount) : merged.OrderBy(p => p.Amount);
            ids.AddRange(ranked.ThenBy(p => p.Id).Skip(skip - start).Take(count).Select(p => p.Id));
        }

        // Without a quote, a listing belongs after the priced offers in either direction.
        if (count < take)
            ids.AddRange(await unavailable.OrderBy(p => p.Name).ThenBy(p => p.Id)
                .Skip(Math.Max(0, skip - availableCount)).Take(take - count).Select(p => p.Id).ToListAsync(ct));
        if (ids.Count == 0) return [];

        var selected = await catalog.Where(p => ids.Contains(p.Id)).ToDictionaryAsync(p => p.Id, ct);
        return [.. ids.Select(id => selected[id])];
    }
}
