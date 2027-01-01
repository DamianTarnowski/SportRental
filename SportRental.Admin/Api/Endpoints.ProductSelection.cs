using Microsoft.EntityFrameworkCore;
using SportRental.Admin.Services;
using SportRental.Admin.Services.Guards;
using SportRental.Infrastructure.Data;
using SportRental.Shared.Time;
using SharedModels = SportRental.Shared.Models;

namespace SportRental.Admin.Api;

public static partial class Endpoints
{
    internal sealed record CatalogFilters(
        string? Search = null, string? Category = null, string? City = null, string? Voivodeship = null,
        string? Tenant = null, Guid? TenantId = null, decimal? MinPrice = null, decimal? MaxPrice = null,
        bool? Available = null);

    private sealed class CatalogMatch
    {
        public required Listing Product { get; init; }
        public bool IsAvailable { get; init; }
    }

    private sealed record CatalogSelection(
        IQueryable<Listing> Listings, IQueryable<CatalogMatch> Matches, CatalogAvailability? Preview);

    /// <summary>The list and map apply identical filters and stock rules before paging or grouping.</summary>
    private static async Task<CatalogSelection> SelectCatalogAsync(
        HttpRequest request, ApplicationDbContext db, CatalogFilters filters, RentalPeriodResult window, CancellationToken ct)
    {
        var (search, category, city, voivodeship, tenant, tenantId, minPrice, maxPrice, available) = filters;
        var catalogTenantId = ResolvePublicCatalogTenantId(request, tenantId);

        // Only a public shop filter can scope the marketplace. The signed-in
        // employee's administrative tenant is not a catalog filter.
        var query = PublicListings(db, catalogTenantId);

        if (!string.IsNullOrWhiteSpace(search))
        {
            var searchCandidates = LegacyPublicTextNormalizer.GetFilterCandidates(search);
            var legacy = searchCandidates.Legacy != searchCandidates.Canonical;
            var wanted = PolishSearch.Pattern(searchCandidates.Canonical);
            var mangled = PolishSearch.Pattern(searchCandidates.Legacy);
            query = query.Where(p =>
                EF.Functions.Like(PolishSearch.Plain(p.Name), wanted, "\\") ||
                (legacy && EF.Functions.Like(PolishSearch.Plain(p.Name), mangled, "\\")) ||
                (p.Description != null &&
                 (EF.Functions.Like(PolishSearch.Plain(p.Description), wanted, "\\") ||
                  (legacy && EF.Functions.Like(PolishSearch.Plain(p.Description), mangled, "\\")))));
        }

        if (!string.IsNullOrWhiteSpace(category))
        {
            var categoryCandidates = LegacyPublicTextNormalizer.GetFilterCandidates(
                SharedModels.CatalogCategory.FilterName(category)!);
            var alias = SharedModels.CatalogCategory.PluralAlias(categoryCandidates.Canonical);
            query = query.Where(p =>
                p.Category != null &&
                (p.Category.Trim().ToLower() == categoryCandidates.Canonical ||
                 p.Category.Trim().ToLower() == categoryCandidates.Legacy ||
                 (alias != null && p.Category.Trim().ToLower() == alias)));
        }

        if (!string.IsNullOrWhiteSpace(city))
        {
            var cityCandidates = LegacyPublicTextNormalizer.GetFilterCandidates(city);
            query = query.Where(p =>
                p.City != null &&
                (p.City.ToLower() == cityCandidates.Canonical ||
                 p.City.ToLower() == cityCandidates.Legacy));
        }

        if (!string.IsNullOrWhiteSpace(voivodeship))
        {
            var voivodeshipCandidates = LegacyPublicTextNormalizer.GetFilterCandidates(voivodeship);
            query = query.Where(p =>
                p.Voivodeship != null &&
                (p.Voivodeship.ToLower() == voivodeshipCandidates.Canonical ||
                 p.Voivodeship.ToLower() == voivodeshipCandidates.Legacy));
        }

        if (!catalogTenantId.HasValue && !string.IsNullOrWhiteSpace(tenant))
        {
            var tenantCandidates = LegacyPublicTextNormalizer.GetFilterCandidates(tenant);
            query = query.Where(p =>
                p.RegisteredName.Trim().ToLower() == tenantCandidates.Canonical ||
                p.RegisteredName.Trim().ToLower() == tenantCandidates.Legacy ||
                p.TenantName != null &&
                (p.TenantName.Trim().ToLower() == tenantCandidates.Canonical ||
                 p.TenantName.Trim().ToLower() == tenantCandidates.Legacy));
        }

        if (minPrice.HasValue)
        {
            query = query.Where(p => p.DailyPrice >= minPrice.Value);
        }

        if (maxPrice.HasValue)
        {
            query = query.Where(p => p.DailyPrice <= maxPrice.Value);
        }

        CatalogAvailability? preview = null;
        if (window is RentalPeriod period)
        {
            // Search descriptions once per snapshot instead of rescanning text
            // for stock, counts and each price rule query. Bound both the first
            // result and all subsequent array parameters. A broad search that
            // exceeds the cap falls through to the full database predicate.
            if (!string.IsNullOrWhiteSpace(search) && db.Database.IsNpgsql())
            {
                const int limit = 16_384;
                var candidates = available == true ? query.Where(p => p.IsAvailable) : query;
                var keys = await candidates.OrderBy(p => p.TenantId).Take(limit + 1)
                    .GroupBy(p => new { p.TenantId, p.IsAvailable })
                    .Select(g => new
                    {
                        g.Key.TenantId,
                        g.Key.IsAvailable,
                        Ids = EF.Functions.ArrayAgg(g.Select(p => p.Id))
                    }).ToListAsync(ct);
                if (keys.Sum(group => group.Ids.Length) <= limit)
                {
                    var ids = keys.SelectMany(group => group.Ids).ToArray();
                    var active = keys.Where(group => group.IsAvailable).ToArray();
                    var tenants = active.Select(group => group.TenantId).ToArray();
                    var stockIds = active.Length == keys.Count ? ids : active.SelectMany(group => group.Ids).ToArray();
                    query = PublicListings(db, catalogTenantId).Where(p => ids.Contains(p.Id));
                    preview = await CatalogAvailability.ForSelectedAsync(db, stockIds, tenants, period, ct);
                }
            }
            preview ??= await CatalogAvailability.LoadAsync(
                db,
                query.Where(p => p.IsAvailable)
                    .Select(p => new InventoryAvailability.ProductCapacity
                    {
                        TenantId = p.TenantId,
                        Id = p.Id,
                        AvailableQuantity = p.Quantity
                    }),
                period,
                ct);
        }

        Guid[] closed = preview?.ClosedTenants ?? [];
        Guid[] full = preview?.FullyBookedProducts ?? [];
        var results = query.Select(p => new CatalogMatch
        {
            Product = p,
            IsAvailable = p.IsAvailable && !closed.Contains(p.TenantId) && !full.Contains(p.Id)
        });
        if (available == true)
            results = results.Where(row => row.IsAvailable);

        return new CatalogSelection(query, results, preview);
    }
}
