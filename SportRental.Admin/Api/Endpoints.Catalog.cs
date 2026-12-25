using System.Security.Claims;
using SportRental.Admin.Services;
using SportRental.Admin.Services.Auth;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;
using SportRental.Infrastructure.Tenancy;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using SportRental.Admin.Services.Contracts;
using SportRental.Admin.Services.Sms;
using SportRental.Admin.Services.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Authentication;
using System.Data;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Identity;
using System.ComponentModel.DataAnnotations;
using System.Text;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.WebUtilities;
using SportRental.Shared.Legal;
using SportRental.Shared.Identity;
using SportRental.Shared.Time;
using SportRental.Shared.Branding;
using SharedModels = SportRental.Shared.Models;

namespace SportRental.Admin.Api
{
    public static partial class Endpoints
    {
        private static void MapCatalogAndTenantEndpoints(RouteGroupBuilder api)
        {
            api.MapGet("/products", [AllowAnonymous] (
                HttpRequest request,
                IDbContextFactory<ApplicationDbContext> dbFactory,
                int? page,
                int? pageSize,
                string? search,
                string? category,
                string? city,
                string? voivodeship,
                string? tenant,
                Guid? tenantId,
                decimal? minPrice,
                decimal? maxPrice,
                bool? available,
                string? sort,
                double? userLat,
                double? userLon,
                string? pickup,
                string? returnAt,
                CancellationToken ct) =>
                GetProductsResultAsync(request, dbFactory, page, pageSize, search, category, city, voivodeship,
                    tenant, tenantId, minPrice, maxPrice, available, sort, userLat, userLon, pickup, returnAt, ct));

            api.MapGet("/products/lookup", [AllowAnonymous] (
                HttpRequest request,
                IDbContextFactory<ApplicationDbContext> dbFactory,
                string? ids,
                CancellationToken ct) =>
                GetCartProductsAsync(request, dbFactory, ids, ct));

            api.MapGet("/products/facets", [AllowAnonymous] (
                IDbContextFactory<ApplicationDbContext> dbFactory,
                CancellationToken ct) =>
                GetProductFacetsResultAsync(dbFactory, ct));

            api.MapGet("/products/{id:guid}", [AllowAnonymous] (
                HttpRequest request,
                IDbContextFactory<ApplicationDbContext> dbFactory,
                Guid id,
                string? pickup,
                string? returnAt,
                bool? alternatives,
                bool? hourly,
                CancellationToken ct) =>
                GetProductByIdResultAsync(request, dbFactory, id, ct, pickup, returnAt, alternatives == true, hourly == true));

            api.MapGet("/tenants", [AllowAnonymous] (
                IDbContextFactory<ApplicationDbContext> dbFactory,
                CancellationToken ct) =>
                GetTenantsResultAsync(dbFactory, ct));

            api.MapGet("/tenants/locations", [AllowAnonymous] (
                IDbContextFactory<ApplicationDbContext> dbFactory,
                Guid? tenantId,
                CancellationToken ct) =>
                GetTenantLocationsResultAsync(dbFactory, ct, tenantId));

            api.MapGet("/contact", [AllowAnonymous] (
                Guid? tenantId,
                IDbContextFactory<ApplicationDbContext> dbFactory,
                CancellationToken ct) =>
                GetPublicContactResultAsync(tenantId, dbFactory, ct));

            MapCatalogPostEndpoints(api);
        }

        internal static async Task<IResult> GetProductsResultAsync(
            HttpRequest request,
            IDbContextFactory<ApplicationDbContext> dbFactory,
            int? page,
            int? pageSize,
            string? search,
            string? category,
            string? city,
            string? voivodeship,
            string? tenant,
            Guid? tenantId,
            decimal? minPrice,
            decimal? maxPrice,
            bool? available,
            string? sort,
            double? userLat,
            double? userLon,
            string? pickup = null,
            string? returnAt = null,
            CancellationToken ct = default)
        {
            {
                var window = ReadCatalogPeriod(pickup, returnAt);
                if (window is RentalPeriodError invalid)
                    return Results.BadRequest(new { error = invalid.Message });

                await using var db = await dbFactory.CreateDbContextAsync(ct);
                db.EnableSystemCrossTenantAccess();
                // A matched product, its shop, the stock counters and the rates must
                // all come from one version even if the shop edits the offer mid-read.
                await using var snapshot = window is RentalPeriod && db.Database.IsRelational()
                    ? await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct) : null;
                var catalogTenantId = ResolvePublicCatalogTenantId(request, tenantId);
                
                // Publiczny katalog jest marketplace'em i nie może dziedziczyć tenant scope
                // z JWT Ownera/SuperAdmina. Wypożyczalnię zawężamy wyłącznie jawnym
                // filtrem, identycznie dla gościa i zalogowanego klienta.
                var query = PublicListings(db, catalogTenantId);

                // Apply filters
                if (!string.IsNullOrWhiteSpace(search))
                {
                    var searchCandidates = LegacyPublicTextNormalizer.GetFilterCandidates(search);
                    query = query.Where(p =>
                        p.Name.ToLower().Contains(searchCandidates.Canonical) ||
                        p.Name.ToLower().Contains(searchCandidates.Legacy) ||
                        (p.Description != null &&
                         (p.Description.ToLower().Contains(searchCandidates.Canonical) ||
                          p.Description.ToLower().Contains(searchCandidates.Legacy))));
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

                var preview = window is RentalPeriod period
                    ? await CatalogAvailability.LoadAsync(db, query.Select(p => p.Id), period, ct)
                    : null;
                Guid[] closed = preview?.ClosedTenants ?? [];
                Guid[] full = preview?.FullyBookedProducts ?? [];
                var results = query.Select(p => new
                {
                    Product = p,
                    IsAvailable = p.IsAvailable && !closed.Contains(p.TenantId) && !full.Contains(p.Id)
                });
                if (available == true)
                    results = results.Where(row => row.IsAvailable);

                var summary = await results
                    .GroupBy(_ => 1)
                    .Select(g => new
                    {
                        TotalCount = g.Count(),
                        AvailableCount = g.Count(row => row.IsAvailable),
                        AveragePrice = g.Average(row => (decimal?)row.Product.DailyPrice) ?? 0m,
                        MinimumPrice = g.Min(row => (decimal?)row.Product.DailyPrice) ?? 0m
                    })
                    .SingleOrDefaultAsync(ct);
                var totalCount = summary?.TotalCount ?? 0;
                var availableCount = summary?.AvailableCount ?? 0;
                var averagePrice = summary?.AveragePrice ?? 0m;
                var minimumPrice = summary?.MinimumPrice ?? 0m;

                var pageSizeNum = Math.Clamp(pageSize ?? 12, 1, 100);
                var totalPages = (int)Math.Ceiling(totalCount / (double)pageSizeNum);
                var pageNum = Math.Clamp(page ?? 1, 1, Math.Max(1, totalPages));
                var skip = (pageNum - 1) * pageSizeNum;
                var order = SharedModels.ProductFilterRequest.ResolveSort(sort?.ToLowerInvariant(), preview is not null);
                List<Listing> items;
                if (preview is not null && order is "period-asc" or "period-desc")
                {
                    items = await PageByPeriodPriceAsync(db, preview, query,
                        results.Where(row => row.IsAvailable).Select(row => row.Product),
                        results.Where(row => !row.IsAvailable).Select(row => row.Product),
                        availableCount, skip, Math.Min(pageSizeNum, totalCount - skip), order == "period-desc", ct);
                }
                else
                {
                    var ordered = order switch
                    {
                        "price-asc" => results.OrderBy(row => row.Product.DailyPrice),
                        "price-desc" => results.OrderByDescending(row => row.Product.DailyPrice),
                        "name" => results.OrderBy(row => row.Product.Name),
                        "distance" when userLat.HasValue && userLon.HasValue =>
                            results.OrderBy(row => row.Product.Lat.HasValue && row.Product.Lon.HasValue
                                ? Math.Sqrt(Math.Pow((row.Product.Lat.Value - userLat.Value) * 111.32, 2) +
                                            Math.Pow((row.Product.Lon.Value - userLon.Value) * 111.32 * Math.Cos(userLat.Value * Math.PI / 180), 2))
                                : 999999),
                        _ => results.OrderByDescending(row => row.IsAvailable).ThenBy(row => row.Product.Name)
                    };
                    items = await ordered.ThenBy(row => row.Product.Id)
                        .Skip(skip).Take(pageSizeNum)
                        .Select(row => row.Product).ToListAsync(ct);
                    if (preview is not null)
                        await preview.LoadRatesAsync(db, [.. items.Select(p => p.Id)], ct);
                }

                if (snapshot is not null)
                    await snapshot.CommitAsync(ct);
                var itemsWithAbsoluteUrls = items.Select(p => Present(p, request, preview)).ToList();

                return Results.Ok(new
                {
                    Items = itemsWithAbsoluteUrls,
                    StockCheckedAtUtc = preview?.AsOfUtc ?? DateTime.UtcNow,
                    TotalCount = totalCount,
                    Page = pageNum,
                    PageSize = pageSizeNum,
                    TotalPages = totalPages,
                    AvailableCount = availableCount,
                    AveragePrice = Math.Round(averagePrice, 2),
                    MinimumPrice = minimumPrice
                });
            }
        }

        internal static async Task<IResult> GetProductFacetsResultAsync(
            IDbContextFactory<ApplicationDbContext> dbFactory,
            CancellationToken ct = default)
        {
            {
                await using var db = await dbFactory.CreateDbContextAsync(ct);
                db.EnableSystemCrossTenantAccess();
                // One row per public shop/category/location combination. Keep counts
                // and sums so that the average stays weighted by individual products.
                var rows = await PublicListings(db, null)
                    .GroupBy(p => new { p.TenantId, p.TenantName, p.Category, p.City, p.Voivodeship })
                    .Select(group => new
                    {
                        group.Key.TenantId,
                        group.Key.TenantName,
                        group.Key.Category,
                        group.Key.City,
                        group.Key.Voivodeship,
                        Count = group.Count(),
                        Available = group.Count(p => p.IsAvailable),
                        TotalPrice = group.Sum(p => p.DailyPrice),
                        MinimumPrice = group.Min(p => p.DailyPrice),
                        MaximumPrice = group.Max(p => p.DailyPrice)
                    })
                    .ToListAsync(ct);
                var count = rows.Sum(row => row.Count);
                return Results.Ok(new SharedModels.ProductCatalogFacetsDto
                {
                    Categories = rows
                        .Select(row => SharedModels.CatalogCategory.FilterName(LegacyPublicTextNormalizer.Normalize(row.Category)))
                        .Where(category => !string.IsNullOrWhiteSpace(category))
                        .Select(category => category!)
                        .OrderBy(category => category, StringComparer.Ordinal)
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .OrderBy(category => category, StringComparer.CurrentCultureIgnoreCase)
                        .ToList(),
                    Locations = rows
                        .Select(row => new SharedModels.ProductCatalogLocationFacetDto
                        {
                            City = LegacyPublicTextNormalizer.Normalize(row.City),
                            Voivodeship = LegacyPublicTextNormalizer.Normalize(row.Voivodeship)
                        })
                        .Where(location =>
                            !string.IsNullOrWhiteSpace(location.City) ||
                            !string.IsNullOrWhiteSpace(location.Voivodeship))
                        .OrderBy(location => location.City, StringComparer.CurrentCultureIgnoreCase)
                        .ThenBy(location => location.Voivodeship, StringComparer.CurrentCultureIgnoreCase)
                        .ThenBy(location => location.City, StringComparer.Ordinal)
                        .ThenBy(location => location.Voivodeship, StringComparer.Ordinal)
                        .DistinctBy(location => new
                        {
                            City = location.City?.ToUpperInvariant(),
                            Voivodeship = location.Voivodeship?.ToUpperInvariant()
                        })
                        .ToList(),
                    Tenants = rows
                        .GroupBy(row => row.TenantId)
                        .Select(group => new SharedModels.ProductCatalogTenantFacetDto
                        {
                            TenantId = group.Key,
                            Name = LegacyPublicTextNormalizer.Normalize(group.First().TenantName) ?? string.Empty
                        })
                        .OrderBy(tenant => tenant.Name)
                        .ThenBy(tenant => tenant.TenantId)
                        .ToList(),
                    TotalCount = count,
                    AvailableCount = rows.Sum(row => row.Available),
                    MinimumPrice = rows.Count > 0 ? rows.Min(row => row.MinimumPrice) : 0m,
                    MaximumPrice = rows.Count > 0 ? rows.Max(row => row.MaximumPrice) : 0m,
                    AveragePrice = count > 0 ? Math.Round(rows.Sum(row => row.TotalPrice) / count, 2) : 0m
                });
            }
        }

        private static RentalPeriodResult ReadCatalogPeriod(string? pickup, string? returnAt) =>
            pickup is null && returnAt is null
                ? default
                : RentalPeriod.ForBooking(RentalPeriod.Parse(pickup), RentalPeriod.Parse(returnAt), DateTime.UtcNow);

        internal static async Task<IResult> GetProductByIdResultAsync(
            HttpRequest request,
            IDbContextFactory<ApplicationDbContext> dbFactory,
            Guid id,
            CancellationToken ct = default,
            string? pickup = null,
            string? returnAt = null,
            bool alternatives = false,
            bool hourly = false)
        {
            var window = ReadCatalogPeriod(pickup, returnAt);
            if (window is RentalPeriodError invalid)
                return Results.BadRequest(new { error = invalid.Message });
            if (hourly && (window is not RentalPeriod hours ||
                !RentalPeriod.MatchesHourlyCharge(hours.StartUtc, hours.EndUtc, hours.Hours)))
                return Results.BadRequest(new { error = RentalPeriod.InvalidHours });

            await using var db = await dbFactory.CreateDbContextAsync(ct);
            db.EnableSystemCrossTenantAccess();
            await using var snapshot = window is RentalPeriod && db.Database.IsRelational()
                ? await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct) : null;
            var catalog = PublicListings(db, ResolvePublicCatalogTenantId(request));
            var selected = catalog.Where(p => p.Id == id);
            var product = await selected.FirstOrDefaultAsync(ct);
            if (product is null)
                return Results.NotFound();
            if (window is not RentalPeriod period)
                return Results.Ok(Present(product, request, null));

            var candidates = alternatives ? Alternatives(catalog, product, hourly) : null;
            await PresentDetailsAsync(db, request, product, candidates, period, hourly, ct);
            if (snapshot is not null)
                await snapshot.CommitAsync(ct);
            return Results.Ok(product);
        }

        internal static async Task<IResult> GetTenantsResultAsync(
            IDbContextFactory<ApplicationDbContext> dbFactory,
            CancellationToken ct = default)
        {
            {
                await using var db = await dbFactory.CreateDbContextAsync(ct);
                db.EnableSystemCrossTenantAccess();

                // The tenant page needs one count and a city, never a copy of every
                // product or of the complete company record. Pick a stable fallback
                // when several products list different cities.
                var stock = db.Products.AsNoTracking()
                    .Where(p => p.IsActive && !p.Disabled && !p.IsDeleted)
                    .GroupBy(p => p.TenantId)
                    .Select(group => new
                    {
                        TenantId = group.Key,
                        ProductCount = group.Count(),
                        ProductCity = group.Min(p => string.IsNullOrWhiteSpace(p.City) ? null : p.City.Trim())
                    });
                var shops = await db.Tenants.AsNoTracking()
                    .Where(t => !t.IsDemo)
                    .Join(stock, t => t.Id, s => s.TenantId, (tenant, products) => new { tenant, products })
                    .LeftJoin(db.CompanyInfos, row => row.tenant.Id, c => c.TenantId,
                        (row, company) => new
                        {
                            row.tenant.Id, row.tenant.Name, row.tenant.LogoUrl,
                            row.tenant.PrimaryColorHex, row.tenant.SecondaryColorHex,
                            row.products.ProductCount, row.products.ProductCity,
                            Company = company == null ? null : company.Name,
                            City = company == null ? null : company.City
                        })
                    .ToListAsync(ct);

                var result = shops.Select(shop => new
                {
                    shop.Id,
                    Name = LegacyPublicTextNormalizer.Normalize(
                        string.IsNullOrWhiteSpace(shop.Company) ? shop.Name : shop.Company.Trim()) ?? shop.Name,
                    shop.LogoUrl,
                    PrimaryColor = BrandColor.NormalizeHex(shop.PrimaryColorHex),
                    SecondaryColor = BrandColor.NormalizeHex(shop.SecondaryColorHex),
                    shop.ProductCount,
                    City = LegacyPublicTextNormalizer.Normalize(
                        string.IsNullOrWhiteSpace(shop.City) ? shop.ProductCity : shop.City.Trim())
                }).OrderBy(shop => shop.Name).ThenBy(shop => shop.Id).ToList();

                return Results.Ok(result);
            }
        }

        internal static async Task<IResult> GetTenantLocationsResultAsync(
            IDbContextFactory<ApplicationDbContext> dbFactory,
            CancellationToken ct = default,
            Guid? tenantId = null)
        {
            {
                await using var db = await dbFactory.CreateDbContextAsync(ct);

                db.EnableSystemCrossTenantAccess();
                var productCounts = await db.Products
                    .IgnoreQueryFilters()
                    .AsNoTracking()
                    .Where(product => (!tenantId.HasValue || product.TenantId == tenantId) &&
                                      product.IsActive && !product.Disabled && !product.IsDeleted)
                    .GroupBy(product => product.TenantId)
                    .Select(group => new { TenantId = group.Key, Count = group.Count() })
                    .ToDictionaryAsync(row => row.TenantId, row => row.Count, ct);

                var locationRows = await db.CompanyInfos
                    .AsNoTracking()
                    .Where(ci => !tenantId.HasValue || ci.TenantId == tenantId)
                    .Join(db.Tenants.Where(t => !t.IsDemo), ci => ci.TenantId, t => t.Id, (ci, t) => new
                    {
                        TenantId = t.Id,
                        CompanyName = ci.Name,
                        TenantName = t.Name,
                        Lat = ci.Lat,
                        Lon = ci.Lon,
                        Address = ci.Address,
                        City = ci.City,
                        Voivodeship = ci.Voivodeship,
                        PhoneNumber = ci.PhoneNumber,
                        Email = ci.Email,
                        LogoUrl = t.LogoUrl
                    })
                    .ToListAsync(ct);

                var tenantIds = locationRows.Select(location => location.TenantId).Distinct().ToList();
                var schedules = await db.BusinessHoursSchedules
                    .IgnoreQueryFilters()
                    .AsNoTracking()
                    .Include(schedule => schedule.Days)
                    .Where(schedule => tenantIds.Contains(schedule.TenantId))
                    .ToListAsync(ct);
                var scheduleByTenant = schedules.ToDictionary(schedule => schedule.TenantId);

                var today = DateOnly.FromDateTime(PolishRentalTime.TodayLocal);
                var exceptionHorizon = today.AddDays(90);
                var exceptions = await db.BusinessHoursExceptions
                    .IgnoreQueryFilters()
                    .AsNoTracking()
                    .Where(exception => tenantIds.Contains(exception.TenantId) &&
                                        exception.Date >= today &&
                                        exception.Date <= exceptionHorizon)
                    .ToListAsync(ct);
                var exceptionsByTenant = exceptions
                    .GroupBy(exception => exception.TenantId)
                    .ToDictionary(group => group.Key, group => (IReadOnlyCollection<BusinessHoursException>)group.ToList());

                var locations = locationRows
                    .Select(location =>
                    {
                        var preferredName = !string.IsNullOrWhiteSpace(location.CompanyName)
                            ? location.CompanyName.Trim()
                            : location.TenantName;
                        return new SharedModels.TenantLocationDto
                        {
                            TenantId = location.TenantId,
                            TenantName = LegacyPublicTextNormalizer.Normalize(preferredName) ?? location.TenantName,
                            Lat = location.Lat,
                            Lon = location.Lon,
                            Address = LegacyPublicTextNormalizer.Normalize(location.Address),
                            City = LegacyPublicTextNormalizer.Normalize(location.City),
                            Voivodeship = LegacyPublicTextNormalizer.Normalize(location.Voivodeship),
                            PhoneNumber = location.PhoneNumber,
                            Email = location.Email,
                            OpeningHours = FormatPublicBusinessHours(
                                scheduleByTenant.GetValueOrDefault(location.TenantId),
                                exceptionsByTenant.GetValueOrDefault(location.TenantId) ?? []),
                            LogoUrl = location.LogoUrl,
                            ProductCount = productCounts.GetValueOrDefault(location.TenantId)
                        };
                    })
                    .Where(location =>
                        location.ProductCount > 0 ||
                        !string.IsNullOrWhiteSpace(location.Email) ||
                        !string.IsNullOrWhiteSpace(location.PhoneNumber) ||
                        !string.IsNullOrWhiteSpace(location.Address) ||
                        !string.IsNullOrWhiteSpace(location.City) ||
                        (location.Lat.HasValue && location.Lon.HasValue && location.Lat != 0 && location.Lon != 0))
                    .ToList();

                return Results.Ok(locations);
            }
        }

        internal static async Task<IResult> GetPublicContactResultAsync(
            Guid? tenantId,
            IDbContextFactory<ApplicationDbContext> dbFactory,
            CancellationToken ct = default)
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);

            var tenantsQuery = db.Tenants
                .IgnoreQueryFilters()
                .AsNoTracking()
                .Where(t => !t.IsDemo);

            if (tenantId.HasValue && tenantId.Value != Guid.Empty)
            {
                tenantsQuery = tenantsQuery.Where(t => t.Id == tenantId.Value);
            }

            var tenants = await tenantsQuery
                .Select(t => new { t.Id, t.Name, t.LogoUrl })
                .ToListAsync(ct);

            if (tenantId.HasValue && tenantId.Value != Guid.Empty && tenants.Count == 0)
            {
                return Results.NotFound(new { error = "Wybrana wypożyczalnia nie istnieje lub nie jest dostępna publicznie." });
            }

            var tenantIds = tenants.Select(t => t.Id).ToList();
            var infos = await db.CompanyInfos
                .IgnoreQueryFilters()
                .AsNoTracking()
                .Where(ci => tenantIds.Contains(ci.TenantId))
                .ToListAsync(ct);
            var infoByTenant = infos
                .GroupBy(ci => ci.TenantId)
                .ToDictionary(g => g.Key, g => g.First());

            var schedules = await db.BusinessHoursSchedules
                .IgnoreQueryFilters()
                .AsNoTracking()
                .Include(s => s.Days)
                .Where(s => tenantIds.Contains(s.TenantId))
                .ToListAsync(ct);
            var scheduleByTenant = schedules.ToDictionary(s => s.TenantId);

            var today = DateOnly.FromDateTime(PolishRentalTime.TodayLocal);
            var exceptionHorizon = today.AddDays(90);
            var exceptions = await db.BusinessHoursExceptions
                .IgnoreQueryFilters()
                .AsNoTracking()
                .Where(e => tenantIds.Contains(e.TenantId) && e.Date >= today && e.Date <= exceptionHorizon)
                .OrderBy(e => e.Date)
                .ToListAsync(ct);
            var exceptionsByTenant = exceptions
                .GroupBy(e => e.TenantId)
                .ToDictionary(g => g.Key, g => (IReadOnlyCollection<BusinessHoursException>)g.ToList());

            var cards = tenants.Select(t =>
            {
                var ci = infoByTenant.GetValueOrDefault(t.Id);
                var upcoming = exceptionsByTenant.GetValueOrDefault(t.Id) ?? [];
                return new
                {
                    TenantId = t.Id,
                    TenantName = t.Name,
                    LogoUrl = t.LogoUrl,
                    Address = LegacyPublicTextNormalizer.Normalize(ci?.Address),
                    City = LegacyPublicTextNormalizer.Normalize(ci?.City),
                    Voivodeship = LegacyPublicTextNormalizer.Normalize(ci?.Voivodeship),
                    PhoneNumber = ci?.PhoneNumber,
                    Email = ci?.Email,
                    OpeningHours = FormatPublicBusinessHours(scheduleByTenant.GetValueOrDefault(t.Id), upcoming),
                    Exceptions = upcoming.Select(ex => new
                    {
                        ex.Date,
                        ex.IsClosed,
                        CustomOpen = ex.CustomOpen?.ToString("HH:mm"),
                        CustomClose = ex.CustomClose?.ToString("HH:mm"),
                        ex.Reason
                    }).ToList()
                };
            }).ToList();

            if (tenantId.HasValue && tenantId.Value != Guid.Empty)
            {
                return Results.Ok(cards[0]);
            }

            return Results.Ok(cards);
        }

        private static void MapCatalogPostEndpoints(RouteGroupBuilder api)
        {
            // POST /api/contact - publiczny formularz kontaktowy klienta do wybranej wypożyczalni.
            api.MapPost("/contact", [AllowAnonymous] async (
                SharedModels.ContactMessageRequest req,
                IDbContextFactory<ApplicationDbContext> dbFactory,
                SportRental.Admin.Services.Email.IEmailSender emailSender,
                IConfiguration configuration,
                ILoggerFactory loggerFactory,
                CancellationToken ct) =>
            {
                var validationResults = new List<ValidationResult>();
                if (!Validator.TryValidateObject(
                        req,
                        new ValidationContext(req),
                        validationResults,
                        validateAllProperties: true))
                {
                    var errors = validationResults
                        .SelectMany(result =>
                        {
                            var members = result.MemberNames.Any()
                                ? result.MemberNames
                                : [string.Empty];
                            return members.Select(member => new
                            {
                                Member = member,
                                Message = result.ErrorMessage ?? "Nieprawidłowa wartość."
                            });
                        })
                        .GroupBy(error => error.Member)
                        .ToDictionary(
                            group => group.Key,
                            group => group.Select(error => error.Message).Distinct().ToArray());

                    return Results.ValidationProblem(errors);
                }

                await using var db = await dbFactory.CreateDbContextAsync(ct);
                var target = await db.Tenants
                    .IgnoreQueryFilters()
                    .AsNoTracking()
                    .Where(tenant => tenant.Id == req.TenantId)
                    .Select(tenant => new
                    {
                        tenant.Id,
                        tenant.Name,
                        tenant.IsDemo,
                        Email = db.CompanyInfos
                            .IgnoreQueryFilters()
                            .Where(info => info.TenantId == tenant.Id)
                            .Select(info => info.Email)
                            .FirstOrDefault(),
                        AdminEmail = db.CompanyInfos
                            .IgnoreQueryFilters()
                            .Where(info => info.TenantId == tenant.Id)
                            .Select(info => info.AdminEmail)
                            .FirstOrDefault()
                    })
                    .FirstOrDefaultAsync(ct);

                // Zapytania kontaktowe kierujemy priorytetowo na AdminEmail właściciela wypożyczalni,
                // a gdy nie jest ustawiony — na publiczny adres kontaktowy firmy.
                var recipientEmail = !string.IsNullOrWhiteSpace(target?.AdminEmail)
                    ? target.AdminEmail
                    : target?.Email;

                // Nie ujawniamy, czy podany identyfikator istnieje ani jaki adres jest skonfigurowany.
                if (target is null || (!target.IsDemo && string.IsNullOrWhiteSpace(recipientEmail)))
                {
                    return Results.UnprocessableEntity(new
                    {
                        error = "Wybrana wypożyczalnia nie obsługuje obecnie wiadomości online."
                    });
                }

                var logger = loggerFactory.CreateLogger("SportRental.Admin.Api.Contact");
                if (target.IsDemo)
                {
                    logger.LogInformation(
                        "DEMO SANDBOX: suppressed public contact message for tenant {TenantId}",
                        target.Id);
                    return Results.Accepted();
                }

                if (!(configuration.GetValue<bool?>("Email:Smtp:Enabled") ?? false))
                {
                    return Results.Json(
                        new { error = "Wysyłka wiadomości jest chwilowo niedostępna. Skontaktuj się z wypożyczalnią bezpośrednio." },
                        statusCode: StatusCodes.Status503ServiceUnavailable);
                }

                static string Encode(string value) =>
                    System.Net.WebUtility.HtmlEncode(value.Trim());

                static string EncodeMultiline(string value) =>
                    Encode(value)
                        .Replace("\r\n", "\n", StringComparison.Ordinal)
                        .Replace('\r', '\n')
                        .Replace("\n", "<br />", StringComparison.Ordinal);

                var safeSubject = req.Subject
                    .Replace('\r', ' ')
                    .Replace('\n', ' ')
                    .Trim();
                var phoneRow = string.IsNullOrWhiteSpace(req.Phone)
                    ? string.Empty
                    : $"<p><strong>Telefon:</strong> {Encode(req.Phone)}</p>";
                var html = $"""
                    <div style="font-family:Arial,sans-serif;color:#1B2350;max-width:600px;">
                        <h2 style="color:#1B2350;">Nowa wiadomość z formularza RentSpot</h2>
                        <p><strong>Wypożyczalnia:</strong> {Encode(target.Name)}</p>
                        <p><strong>Nadawca:</strong> {Encode(req.Name)}</p>
                        <p><strong>Email:</strong> {Encode(req.Email)}</p>
                        {phoneRow}
                        <p><strong>Temat:</strong> {Encode(safeSubject)}</p>
                        <div style="background:#f8f9fa;border-left:4px solid #C83645;padding:12px 16px;margin-top:12px;">
                            <strong>Wiadomość:</strong><br />{EncodeMultiline(req.Message)}
                        </div>
                    </div>
                    """;

                await emailSender.SendEmailAsync(
                    recipientEmail!,
                    $"[RentSpot] {safeSubject}",
                    html,
                    replyTo: req.Email.Trim());

                return Results.Accepted();
            }).RequireRateLimiting("auth");

            // POST /api/payments/quote - wycena płatności
            api.MapPost("/payments/quote", [AllowAnonymous] async (
                IDbContextFactory<ApplicationDbContext> dbFactory,
                ITenantProvider tenantProvider,
                SharedModels.PaymentQuoteRequest req,
                CancellationToken ct) =>
            {
                await using var db = await dbFactory.CreateDbContextAsync(ct);
                var tenantId = tenantProvider.GetCurrentTenantId() ?? Guid.Empty;

                try
                {
                    var computation = await Payments.PaymentCalculator.ComputeAsync(tenantId, req, db, ct);
                    var tenantIds = computation.Tenants.Select(group => group.TenantId).Distinct().ToList();
                    var tenantNames = await db.Tenants.IgnoreQueryFilters()
                        .AsNoTracking()
                        .Where(tenant => tenantIds.Contains(tenant.Id))
                        .ToDictionaryAsync(tenant => tenant.Id, tenant => tenant.Name, ct);
                    var companyInfos = await db.CompanyInfos.IgnoreQueryFilters()
                        .AsNoTracking()
                        .Where(info => tenantIds.Contains(info.TenantId))
                        .ToDictionaryAsync(info => info.TenantId, ct);

                    return Results.Ok(new SharedModels.PaymentQuoteResponse
                    {
                        IsPreview = tenantIds.Any(SportRental.Admin.Data.SampleCatalog.IsSample),
                        SubtotalBeforeDiscounts = computation.SubtotalBeforeDiscounts,
                        DiscountAmount = computation.DiscountAmount,
                        TotalAmount = computation.TotalAmount,
                        VoucherAmount = computation.VoucherAmount,
                        AmountDueAtPickup = computation.AmountDueAtPickup,
                        DepositAmount = computation.DepositAmount,
                        Currency = "PLN",
                        RentalDays = computation.RentalDays,
                        RentalCount = computation.Tenants.Count,
                        Items = computation.Tenants
                            .SelectMany(group => group.Items.Select(item => new SharedModels.PaymentQuoteItemBreakdown
                            {
                                ProductId = item.ProductId,
                                Subtotal = item.Subtotal,
                                UnitPrice = group.RentalType == SharedModels.RentalTypeDto.Hourly
                                    ? item.PricePerHour : item.PricePerDay
                            }))
                            .ToList(),
                        Tenants = computation.Tenants
                            .Select(group =>
                            {
                                companyInfos.TryGetValue(group.TenantId, out var company);
                                var terms = BuildRentalTermsSummary(company);
                                return new SharedModels.TenantQuoteBreakdown
                                {
                                    IsPreview = SportRental.Admin.Data.SampleCatalog.IsSample(group.TenantId),
                                    TenantId = group.TenantId,
                                    TenantName = tenantNames.GetValueOrDefault(group.TenantId) ?? "Wypożyczalnia",
                                    PickupAddress = company?.Address,
                                    PickupCity = company?.City,
                                    PhoneNumber = company?.PhoneNumber,
                                    Email = company?.Email,
                                    OpeningHours = company?.OpeningHours,
                                    StartDateUtc = group.StartDateUtc,
                                    EndDateUtc = group.EndDateUtc,
                                    RentalType = group.RentalType,
                                    HoursRented = group.HoursRented,
                                    RentalDays = group.RentalDays,
                                    SubtotalBeforeDiscounts = group.SubtotalBeforeDiscounts,
                                    AppliedDiscountCode = group.AppliedDiscountCode,
                                    DiscountAmount = group.DiscountAmount,
                                    TotalAmount = group.TotalAmount,
                                    AppliedVoucherCode = group.AppliedVoucherCode,
                                    VoucherAmount = group.VoucherAmount,
                                    AmountDueAtPickup = group.AmountDueAtPickup,
                                    DepositAmount = group.DepositAmount,
                                    RentalTerms = terms
                                };
                            })
                            .ToList()
                    });
                }
                catch (InvalidOperationException ex)
                {
                    return Results.BadRequest(new { error = ex.Message });
                }
            });
        }
    }
}
