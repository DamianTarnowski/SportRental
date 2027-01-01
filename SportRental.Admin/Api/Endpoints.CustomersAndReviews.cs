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
        // Customer endpoints for WASM client
        private static void MapCustomerEndpoints(IEndpointRouteBuilder api)
        {
            // GET /api/customers/by-email?email=xxx
            // Auth: tylko własny email (zapobiega enumeracji PII — SEC-A03) albo admin.
            api.MapGet("/customers/by-email", [Authorize(AuthenticationSchemes = ApiAuthSchemes)] async (
                IDbContextFactory<ApplicationDbContext> dbFactory,
                System.Security.Claims.ClaimsPrincipal user,
                string? email,
                CancellationToken ct) =>
            {
                if (string.IsNullOrWhiteSpace(email))
                {
                    return Results.BadRequest(new { error = "Email query parameter is required." });
                }

                var normalizedEmail = email.Trim().ToLower();
                var ownEmail = user.FindFirst(ClaimTypes.Email)?.Value?.Trim().ToLower();

                if (!user.IsAdmin() && !string.Equals(normalizedEmail, ownEmail, StringComparison.Ordinal))
                {
                    return Results.NotFound();
                }

                await using var db = await dbFactory.CreateDbContextAsync(ct);
                var (tenantId, isSuperAdmin) = ResolveTenantContext(user);

                IQueryable<Customer> query;
                if (!user.IsAdmin())
                {
                    var ownCustomerId = user.GetCustomerId();
                    if (!ownCustomerId.HasValue)
                        return Results.NotFound();

                    query = db.Customers.IgnoreQueryFilters()
                        .Where(c => c.Id == ownCustomerId.Value);
                }
                else
                {
                    if (!isSuperAdmin && tenantId == Guid.Empty)
                        return Results.Forbid();

                    query = db.Customers.IgnoreQueryFilters()
                        .Where(c => c.Email != null && c.Email.ToLower() == normalizedEmail);
                    if (tenantId != Guid.Empty)
                    {
                        query = query.Where(c => c.TenantId == tenantId ||
                            db.Rentals.IgnoreQueryFilters()
                                .Any(r => r.CustomerId == c.Id && r.TenantId == tenantId));
                    }
                }

                var customer = await query.AsNoTracking().FirstOrDefaultAsync(ct);
                return customer is null
                    ? Results.NotFound()
                    : Results.Ok(ToCustomerDto(customer, includeNotes: user.IsAdmin()));
            });

            // GET /api/customers/{id}
            // Auth: tylko własny customer-id (ownership) albo admin (SEC-A03).
            api.MapGet("/customers/{id:guid}", [Authorize(AuthenticationSchemes = ApiAuthSchemes)] async (
                IDbContextFactory<ApplicationDbContext> dbFactory,
                System.Security.Claims.ClaimsPrincipal user,
                Guid id,
                CancellationToken ct) =>
            {
                var customerIdFromClaim = user.GetCustomerId();
                if (!user.IsAdmin() && customerIdFromClaim != id)
                {
                    return Results.NotFound();
                }

                await using var db = await dbFactory.CreateDbContextAsync(ct);
                var (tenantId, isSuperAdmin) = ResolveTenantContext(user);

                if (user.IsAdmin() && !isSuperAdmin && tenantId == Guid.Empty)
                    return Results.Forbid();

                var query = db.Customers.IgnoreQueryFilters().Where(c => c.Id == id);
                if (user.IsAdmin() && !isSuperAdmin)
                {
                    query = query.Where(c => c.TenantId == tenantId ||
                        db.Rentals.IgnoreQueryFilters()
                            .Any(r => r.CustomerId == c.Id && r.TenantId == tenantId));
                }

                var customer = await query.AsNoTracking().FirstOrDefaultAsync(ct);
                return customer is null
                    ? Results.NotFound()
                    : Results.Ok(ToCustomerDto(customer, includeNotes: user.IsAdmin()));
            });

            // POST /api/customers
            // Tworzenie klientów przez panel jest operacją pracowniczą. Publiczny checkout
            // zakłada bezpieczną sesję przez /api/auth/guest-session.
            api.MapPost("/customers", [Authorize(
                AuthenticationSchemes = ApiAuthSchemes,
                Roles = "Owner,Employee,SuperAdmin")] async (
                IDbContextFactory<ApplicationDbContext> dbFactory,
                ITenantProvider tenantProvider,
                SharedModels.CreateCustomerRequest req,
                CancellationToken ct) =>
            {
                await using var db = await dbFactory.CreateDbContextAsync(ct);
                var tenantId = tenantProvider.GetCurrentTenantId() ?? Guid.Empty;
                if (tenantId == Guid.Empty)
                    return Results.BadRequest(new { error = "Wybierz tenant przed utworzeniem klienta." });

                var validationResults = new List<ValidationResult>();
                if (!Validator.TryValidateObject(req, new ValidationContext(req), validationResults, true))
                {
                    return Results.ValidationProblem(validationResults
                        .SelectMany(result => result.MemberNames.Select(member => new
                        {
                            Member = member,
                            Message = result.ErrorMessage ?? "Nieprawidłowa wartość."
                        }))
                        .GroupBy(error => error.Member)
                        .ToDictionary(group => group.Key, group =>
                            group.Select(error => error.Message).Distinct().ToArray()));
                }

                var normalizedEmail = req.Email?.Trim();

                if (!string.IsNullOrEmpty(normalizedEmail))
                {
                    var query = db.Customers.IgnoreQueryFilters()
                        .Where(c => c.Email != null && c.Email.ToLower() == normalizedEmail.ToLower());

                    if (tenantId != Guid.Empty)
                    {
                        query = query.Where(c => c.TenantId == tenantId);
                    }

                    if (await query.AnyAsync(ct))
                    {
                        return Results.Conflict(new { error = "Customer with the provided email already exists." });
                    }
                }

                SportRental.Shared.Validation.PolishNipValidator.TryNormalize(req.Nip, out var normalizedNip);

                var customer = new Customer
                {
                    Id = Guid.NewGuid(),
                    TenantId = tenantId,
                    FullName = req.FullName.Trim(),
                    Email = normalizedEmail,
                    PhoneNumber = req.PhoneNumber?.Trim(),
                    Address = req.Address?.Trim(),
                    DocumentNumber = req.DocumentNumber?.Trim(),
                    CompanyName = string.IsNullOrWhiteSpace(req.CompanyName) ? null : req.CompanyName.Trim(),
                    Nip = normalizedNip,
                    // Publiczny klient nie może wpisywać wewnętrznych notatek CRM.
                    Notes = null,
                    CreatedAtUtc = DateTime.UtcNow
                };

                await db.Customers.AddAsync(customer, ct);
                await db.SaveChangesAsync(ct);

                return Results.Created($"/api/customers/{customer.Id}", ToCustomerDto(customer, includeNotes: true));
            });

            // PUT /api/customers/{id}
            // Auth: tylko własny customer-id albo admin (SEC-A03).
            api.MapPut("/customers/{id:guid}", [Authorize(AuthenticationSchemes = ApiAuthSchemes)] async (
                IDbContextFactory<ApplicationDbContext> dbFactory,
                ITenantProvider tenantProvider,
                System.Security.Claims.ClaimsPrincipal user,
                Guid id,
                SharedModels.CreateCustomerRequest req,
                Kombajn.AspNetCore.KombajnErrorReporter errorReporter,
                CancellationToken ct) =>
            {
                var customerIdFromClaim = user.GetCustomerId();
                if (!user.IsAdmin() && customerIdFromClaim != id)
                {
                    return Results.NotFound();
                }

                await using var db = await dbFactory.CreateDbContextAsync(ct);
                var tenantId = tenantProvider.GetCurrentTenantId() ?? Guid.Empty;

                var validationResults = new List<ValidationResult>();
                if (!Validator.TryValidateObject(req, new ValidationContext(req), validationResults, true))
                {
                    return Results.ValidationProblem(validationResults
                        .SelectMany(result => result.MemberNames.Select(member => new
                        {
                            Member = member,
                            Message = result.ErrorMessage ?? "Nieprawidłowa wartość."
                        }))
                        .GroupBy(error => error.Member)
                        .ToDictionary(group => group.Key, group =>
                            group.Select(error => error.Message).Distinct().ToArray()));
                }

                // An edit may come from an older tab. Compare the original values
                // under the same row lock as the write, without locking the form
                // for the whole time the customer is filling it in.
                await using var edit = req.ExpectedProfile is not null && db.Database.IsNpgsql()
                    ? await db.Database.BeginTransactionAsync(ct) : null;
                var customer = edit is not null
                    ? await db.Customers.FromSqlInterpolated($"SELECT * FROM \"Customers\" WHERE \"Id\" = {id} FOR UPDATE")
                        .IgnoreQueryFilters().SingleOrDefaultAsync(ct)
                    : await db.Customers.IgnoreQueryFilters().FirstOrDefaultAsync(c => c.Id == id, ct);

                if (customer is null)
                {
                    return Results.NotFound();
                }

                if (user.IsAdmin() && !user.IsInRole(SportRental.Shared.Identity.RoleNames.SuperAdmin))
                {
                    if (tenantId == Guid.Empty)
                        return Results.Forbid();

                    // Wynajem daje tenantowi prawo wglądu do danych potrzebnych do
                    // realizacji usługi, ale nie prawo zmiany globalnej tożsamości
                    // klienta marketplace ani profilu należącego do innego tenanta.
                    if (customer.TenantId != tenantId)
                        return Results.NotFound();

                    var isSharedIdentity = await db.MarketplaceOrders.IgnoreQueryFilters()
                        .AnyAsync(order => order.CustomerId == customer.Id, ct) ||
                        await db.Rentals.IgnoreQueryFilters()
                            .AnyAsync(rental => rental.CustomerId == customer.Id && rental.TenantId != tenantId, ct);
                    if (isSharedIdentity)
                        return Results.NotFound();
                }

                if (req.ExpectedProfile is { } original &&
                    !original.Matches(SharedModels.CustomerProfileSnapshot.From(ToCustomerDto(customer)), req.KeepInvoiceDetails))
                {
                    const string code = SharedModels.CustomerProfileSnapshot.ConflictCode;
                    const string message = SharedModels.CustomerProfileSnapshot.ConflictMessage;
                    errorReporter.ReportRefusal(code, message);
                    return Results.Conflict(new { code, error = message });
                }

                var normalizedEmail = req.Email?.Trim();
                var emailChanged = !string.Equals(customer.Email?.Trim(), normalizedEmail, StringComparison.OrdinalIgnoreCase);

                if (!user.IsAdmin() && emailChanged)
                {
                    return Results.BadRequest(new
                    {
                        error = "Adres e-mail konta można zmienić wyłącznie po ponownej weryfikacji."
                    });
                }

                if (!string.IsNullOrEmpty(normalizedEmail) && emailChanged)
                {
                    var conflictQuery = db.Customers.IgnoreQueryFilters()
                        .Where(c => c.Id != id && c.Email != null && c.Email.ToLower() == normalizedEmail.ToLower());

                    if (tenantId != Guid.Empty)
                    {
                        conflictQuery = conflictQuery.Where(c => c.TenantId == tenantId);
                    }

                    if (await conflictQuery.AnyAsync(ct))
                    {
                        return Results.Conflict(new { error = "Customer with the provided email already exists." });
                    }
                }

                SportRental.Shared.Validation.PolishNipValidator.TryNormalize(req.Nip, out var normalizedNip);

                customer.FullName = req.FullName.Trim();
                customer.Email = normalizedEmail;
                customer.PhoneNumber = req.PhoneNumber?.Trim();
                customer.Address = req.Address?.Trim();
                customer.DocumentNumber = req.DocumentNumber?.Trim();
                if (!req.KeepInvoiceDetails)
                {
                    customer.CompanyName = string.IsNullOrWhiteSpace(req.CompanyName) ? null : req.CompanyName.Trim();
                    customer.Nip = normalizedNip;
                }
                if (user.IsAdmin())
                    customer.Notes = req.Notes;

                await db.SaveChangesAsync(ct);
                if (edit is not null)
                    await edit.CommitAsync(ct);

                return Results.Ok(ToCustomerDto(customer, includeNotes: user.IsAdmin()));
            });
        }

        private static SharedModels.CustomerDto ToCustomerDto(Customer c, bool includeNotes = false) => new()
        {
            Id = c.Id,
            FullName = c.FullName,
            Email = c.Email ?? string.Empty,
            PhoneNumber = c.PhoneNumber ?? string.Empty,
            Address = c.Address,
            DocumentNumber = c.DocumentNumber,
            CompanyName = c.CompanyName,
            Nip = c.Nip,
            // Notatki są wewnętrznym polem CRM i nie mogą trafiać do publicznego klienta.
            Notes = includeNotes ? c.Notes : null
        };

        // Opinie klientów po zakończonym wynajmie.
        // - POST wymaga auth: ustawia opinię tylko klient który faktycznie wypożyczył (Rental.CustomerId)
        //   i tylko gdy Rental.Status = Completed. Jeden review per Rental (unique index).
        // - GET publiczny (anonymous), filtrowany po tenantId z routy. Ukryte przez moderację (IsHidden=true) nie są zwracane.
        private static void MapReviewEndpoints(IEndpointRouteBuilder api)
        {
            // POST /api/reviews — klient wystawia opinię dla swojego zakończonego wynajmu.
            api.MapPost("/reviews", [Authorize(AuthenticationSchemes = ApiAuthSchemes)] async (
                IDbContextFactory<ApplicationDbContext> dbFactory,
                ITenantProvider tenantProvider,
                ClaimsPrincipal user,
                SharedModels.CreateRentalReviewRequest req,
                CancellationToken ct) =>
            {
                var customerId = user.GetCustomerId();
                if (customerId is null)
                {
                    return Results.Forbid();
                }

                if (req.QualityScore is < 0 or > 10 ||
                    req.PriceScore is < 0 or > 10 ||
                    req.ServiceScore is < 0 or > 10)
                {
                    return Results.BadRequest(new { error = "Scores must be between 0 and 10." });
                }

                await using var db = await dbFactory.CreateDbContextAsync(ct);

                var rental = await db.Rentals.IgnoreQueryFilters()
                    .FirstOrDefaultAsync(r => r.Id == req.RentalId, ct);

                if (rental is null || rental.CustomerId != customerId.Value)
                {
                    return Results.NotFound();
                }

                if (rental.Status != RentalStatus.Completed)
                {
                    return Results.BadRequest(new { error = "Only completed rentals can be reviewed." });
                }

                var alreadyExists = await db.RentalReviews.IgnoreQueryFilters()
                    .AnyAsync(rr => rr.RentalId == rental.Id, ct);

                if (alreadyExists)
                {
                    return Results.Conflict(new { error = "Review for this rental already exists." });
                }

                // Walidacja per-item reviews (opcjonalnych)
                List<RentalItemReview>? itemReviews = null;
                if (req.ItemReviews is { Count: > 0 })
                {
                    var rentalItemIds = await db.RentalItems.IgnoreQueryFilters()
                        .Where(ri => ri.RentalId == rental.Id)
                        .Select(ri => new { ri.Id, ri.ProductId })
                        .ToListAsync(ct);
                    var validItemIds = rentalItemIds.ToDictionary(x => x.Id, x => x.ProductId);

                    var seen = new HashSet<Guid>();
                    itemReviews = new List<RentalItemReview>();
                    foreach (var ir in req.ItemReviews)
                    {
                        if (ir.Rating is < 0 or > 10)
                            return Results.BadRequest(new { error = $"Item rating must be 0-10 (got {ir.Rating})." });
                        if (!validItemIds.TryGetValue(ir.RentalItemId, out var productId))
                            return Results.BadRequest(new { error = $"RentalItem {ir.RentalItemId} does not belong to this rental." });
                        if (!seen.Add(ir.RentalItemId))
                            return Results.BadRequest(new { error = "Duplicate per-item review." });

                        itemReviews.Add(new RentalItemReview
                        {
                            Id = Guid.NewGuid(),
                            RentalItemId = ir.RentalItemId,
                            ProductId = productId,
                            Rating = ir.Rating,
                            Comment = string.IsNullOrWhiteSpace(ir.Comment) ? null : ir.Comment.Trim(),
                            CreatedAtUtc = DateTime.UtcNow
                        });
                    }
                }

                var review = new RentalReview
                {
                    Id = Guid.NewGuid(),
                    TenantId = rental.TenantId,
                    RentalId = rental.Id,
                    CustomerId = customerId.Value,
                    QualityScore = req.QualityScore,
                    PriceScore = req.PriceScore,
                    ServiceScore = req.ServiceScore,
                    Comment = string.IsNullOrWhiteSpace(req.Comment) ? null : req.Comment.Trim(),
                    IsHidden = false,
                    CreatedAtUtc = DateTime.UtcNow
                };

                if (itemReviews is not null)
                {
                    foreach (var ir in itemReviews)
                    {
                        ir.RentalReviewId = review.Id;
                        review.ItemReviews.Add(ir);
                    }
                }

                await db.RentalReviews.AddAsync(review, ct);
                await db.SaveChangesAsync(ct);

                return Results.Created($"/api/reviews/{review.Id}", ToReviewDto(review, customerAnonymized: null));
            });

            // GET /api/tenants/{tenantId}/reviews — publiczna lista opinii dla tenanta.
            api.MapGet("/tenants/{tenantId:guid}/reviews", [AllowAnonymous] (
                IDbContextFactory<ApplicationDbContext> dbFactory,
                Guid tenantId,
                int? page,
                int? pageSize,
                CancellationToken ct) =>
                GetTenantReviewsResultAsync(dbFactory, tenantId, page, pageSize, ct));

            // GET /api/tenants/{tenantId}/reviews/summary — średnie i łączna liczba opinii.
            api.MapGet("/tenants/{tenantId:guid}/reviews/summary", [AllowAnonymous] (
                IDbContextFactory<ApplicationDbContext> dbFactory,
                Guid tenantId,
                CancellationToken ct) =>
                GetTenantReviewSummaryResultAsync(dbFactory, tenantId, ct));

            // GET /api/reviews — publiczna globalna lista opinii (wszystkich tenantów).
            api.MapGet("/reviews", [AllowAnonymous] (
                IDbContextFactory<ApplicationDbContext> dbFactory,
                int? page,
                int? pageSize,
                CancellationToken ct) =>
                GetReviewsResultAsync(dbFactory, page, pageSize, ct));

            // GET /api/reviews/summary — agregat globalny wszystkich opinii.
            api.MapGet("/reviews/summary", [AllowAnonymous] (
                IDbContextFactory<ApplicationDbContext> dbFactory,
                CancellationToken ct) =>
                GetReviewSummaryResultAsync(dbFactory, ct));

            MapReviewOptOutEndpoint(api);
        }

        internal static async Task<IResult> GetTenantReviewsResultAsync(
            IDbContextFactory<ApplicationDbContext> dbFactory,
            Guid tenantId,
            int? page,
            int? pageSize,
            CancellationToken ct = default)
        {
            {
                var take = Math.Clamp(pageSize ?? 20, 1, 100);
                var skip = Math.Max(0, ((page ?? 1) - 1) * take);

                await using var db = await dbFactory.CreateDbContextAsync(ct);

                var query = db.RentalReviews.IgnoreQueryFilters()
                    .AsNoTracking()
                    .Where(r => r.TenantId == tenantId &&
                                !r.IsHidden &&
                                !db.Tenants.IgnoreQueryFilters().Any(t => t.Id == r.TenantId && t.IsDemo));

                var items = await query
                    .OrderByDescending(r => r.CreatedAtUtc)
                    .Skip(skip).Take(take)
                    .Select(r => new
                    {
                        r.Id,
                        r.RentalId,
                        r.TenantId,
                        CustomerName = r.Customer != null ? r.Customer.FullName : "Klient",
                        r.QualityScore,
                        r.PriceScore,
                        r.ServiceScore,
                        r.Comment,
                        r.OwnerReply,
                        r.OwnerReplyAtUtc,
                        r.CreatedAtUtc,
                        ItemReviews = r.ItemReviews.Select(ir => new SharedModels.RentalItemReviewDto
                        {
                            Id = ir.Id,
                            RentalItemId = ir.RentalItemId,
                            ProductId = ir.ProductId,
                            ProductName = ir.Product != null ? ir.Product.Name : "Sprzęt",
                            Rating = ir.Rating,
                            Comment = ir.Comment
                        }).ToList()
                    })
                    .ToListAsync(ct);

                string? resolvedTenantName = null;
                if (items.Count > 0)
                {
                    var companyName = await db.CompanyInfos.IgnoreQueryFilters().AsNoTracking()
                        .Where(ci => ci.TenantId == tenantId)
                        .Select(ci => ci.Name)
                        .FirstOrDefaultAsync(ct);
                    var rawTenantName = await db.Tenants.IgnoreQueryFilters().AsNoTracking()
                        .Where(t => t.Id == tenantId)
                        .Select(t => t.Name)
                        .FirstOrDefaultAsync(ct);
                    resolvedTenantName = LegacyPublicTextNormalizer.Normalize(
                        !string.IsNullOrWhiteSpace(companyName) ? companyName : rawTenantName);
                }

                var result = items.Select(r => new SharedModels.RentalReviewDto
                {
                    Id = r.Id,
                    RentalId = r.RentalId,
                    TenantId = r.TenantId,
                    TenantName = resolvedTenantName,
                    CustomerName = AnonymizeName(r.CustomerName),
                    QualityScore = r.QualityScore,
                    PriceScore = r.PriceScore,
                    ServiceScore = r.ServiceScore,
                    AverageScore = (r.QualityScore + r.PriceScore + r.ServiceScore) / 3.0,
                    Comment = r.Comment,
                    OwnerReply = r.OwnerReply,
                    OwnerReplyAtUtc = r.OwnerReplyAtUtc,
                    CreatedAtUtc = r.CreatedAtUtc,
                    ItemReviews = r.ItemReviews
                }).ToList();

                return Results.Ok(result);
            }
        }

        internal static async Task<IResult> GetTenantReviewSummaryResultAsync(
            IDbContextFactory<ApplicationDbContext> dbFactory,
            Guid tenantId,
            CancellationToken ct = default)
        {
            {
                await using var db = await dbFactory.CreateDbContextAsync(ct);

                var query = db.RentalReviews.IgnoreQueryFilters()
                    .AsNoTracking()
                    .Where(r => r.TenantId == tenantId &&
                                !r.IsHidden &&
                                !db.Tenants.IgnoreQueryFilters().Any(t => t.Id == r.TenantId && t.IsDemo));

                var agg = await query
                    .GroupBy(_ => 1)
                    .Select(g => new
                    {
                        Count = g.Count(),
                        AvgQ = g.Average(r => (double)r.QualityScore),
                        AvgP = g.Average(r => (double)r.PriceScore),
                        AvgS = g.Average(r => (double)r.ServiceScore)
                    })
                    .SingleOrDefaultAsync(ct);

                if (agg is null || agg.Count == 0)
                {
                    return Results.Ok(new SharedModels.ReviewSummaryDto());
                }

                return Results.Ok(new SharedModels.ReviewSummaryDto
                {
                    Count = agg.Count,
                    AverageQuality = Math.Round(agg.AvgQ, 2),
                    AveragePrice = Math.Round(agg.AvgP, 2),
                    AverageService = Math.Round(agg.AvgS, 2),
                    AverageOverall = Math.Round((agg.AvgQ + agg.AvgP + agg.AvgS) / 3.0, 2)
                });
            }
        }

        internal static async Task<IResult> GetReviewsResultAsync(
            IDbContextFactory<ApplicationDbContext> dbFactory,
            int? page,
            int? pageSize,
            CancellationToken ct = default)
        {
            {
                var take = Math.Clamp(pageSize ?? 20, 1, 100);
                var skip = Math.Max(0, ((page ?? 1) - 1) * take);

                await using var db = await dbFactory.CreateDbContextAsync(ct);

                var items = await db.RentalReviews.IgnoreQueryFilters()
                    .AsNoTracking()
                    .Where(r => !r.IsHidden &&
                                !db.Tenants.IgnoreQueryFilters().Any(t => t.Id == r.TenantId && t.IsDemo))
                    .OrderByDescending(r => r.CreatedAtUtc)
                    .Skip(skip).Take(take)
                    .Select(r => new
                    {
                        r.Id,
                        r.RentalId,
                        r.TenantId,
                        CustomerName = r.Customer != null ? r.Customer.FullName : "Klient",
                        r.QualityScore,
                        r.PriceScore,
                        r.ServiceScore,
                        r.Comment,
                        r.OwnerReply,
                        r.OwnerReplyAtUtc,
                        r.CreatedAtUtc,
                        ItemReviews = r.ItemReviews.Select(ir => new SharedModels.RentalItemReviewDto
                        {
                            Id = ir.Id,
                            RentalItemId = ir.RentalItemId,
                            ProductId = ir.ProductId,
                            ProductName = ir.Product != null ? ir.Product.Name : "Sprzęt",
                            Rating = ir.Rating,
                            Comment = ir.Comment
                        }).ToList()
                    })
                    .ToListAsync(ct);

                var tenantNamesById = new Dictionary<Guid, string?>();
                if (items.Count > 0)
                {
                    var distinctTenantIds = items.Select(i => i.TenantId).Distinct().ToList();
                    var companyNames = await db.CompanyInfos.IgnoreQueryFilters().AsNoTracking()
                        .Where(ci => distinctTenantIds.Contains(ci.TenantId))
                        .ToDictionaryAsync(ci => ci.TenantId, ci => ci.Name, ct);
                    var rawTenantNames = await db.Tenants.IgnoreQueryFilters().AsNoTracking()
                        .Where(t => distinctTenantIds.Contains(t.Id))
                        .ToDictionaryAsync(t => t.Id, t => t.Name, ct);

                    foreach (var tid in distinctTenantIds)
                    {
                        var preferred = companyNames.TryGetValue(tid, out var cName) && !string.IsNullOrWhiteSpace(cName)
                            ? cName
                            : rawTenantNames.GetValueOrDefault(tid);
                        tenantNamesById[tid] = LegacyPublicTextNormalizer.Normalize(preferred);
                    }
                }

                var result = items.Select(r => new SharedModels.RentalReviewDto
                {
                    Id = r.Id,
                    RentalId = r.RentalId,
                    TenantId = r.TenantId,
                    TenantName = tenantNamesById.GetValueOrDefault(r.TenantId),
                    CustomerName = AnonymizeName(r.CustomerName),
                    QualityScore = r.QualityScore,
                    PriceScore = r.PriceScore,
                    ServiceScore = r.ServiceScore,
                    AverageScore = (r.QualityScore + r.PriceScore + r.ServiceScore) / 3.0,
                    Comment = r.Comment,
                    OwnerReply = r.OwnerReply,
                    OwnerReplyAtUtc = r.OwnerReplyAtUtc,
                    CreatedAtUtc = r.CreatedAtUtc,
                    ItemReviews = r.ItemReviews
                }).ToList();

                return Results.Ok(result);
            }
        }

        internal static async Task<IResult> GetReviewSummaryResultAsync(
            IDbContextFactory<ApplicationDbContext> dbFactory,
            CancellationToken ct = default)
        {
            {
                await using var db = await dbFactory.CreateDbContextAsync(ct);

                var query = db.RentalReviews.IgnoreQueryFilters()
                    .AsNoTracking()
                    .Where(r => !r.IsHidden &&
                                !db.Tenants.IgnoreQueryFilters().Any(t => t.Id == r.TenantId && t.IsDemo));

                var agg = await query
                    .GroupBy(_ => 1)
                    .Select(g => new
                    {
                        Count = g.Count(),
                        AvgQ = g.Average(r => (double)r.QualityScore),
                        AvgP = g.Average(r => (double)r.PriceScore),
                        AvgS = g.Average(r => (double)r.ServiceScore)
                    })
                    .SingleOrDefaultAsync(ct);

                if (agg is null || agg.Count == 0)
                {
                    return Results.Ok(new SharedModels.ReviewSummaryDto());
                }

                return Results.Ok(new SharedModels.ReviewSummaryDto
                {
                    Count = agg.Count,
                    AverageQuality = Math.Round(agg.AvgQ, 2),
                    AveragePrice = Math.Round(agg.AvgP, 2),
                    AverageService = Math.Round(agg.AvgS, 2),
                    AverageOverall = Math.Round((agg.AvgQ + agg.AvgP + agg.AvgS) / 3.0, 2)
                });
            }
        }

        private static void MapReviewOptOutEndpoint(IEndpointRouteBuilder api)
        {
            // POST /api/reviews/opt-out — link z maila. Token = Customer.Id chroniony przez DataProtection.
            api.MapPost("/reviews/opt-out", [AllowAnonymous] async (
                IDbContextFactory<ApplicationDbContext> dbFactory,
                IDataProtectionProvider protectorProvider,
                string? token,
                CancellationToken ct) =>
            {
                if (string.IsNullOrWhiteSpace(token)) return Results.BadRequest(new { error = "Token required." });

                Guid customerId;
                try
                {
                    var protector = protectorProvider.CreateProtector("ReviewOptOut");
                    var raw = protector.Unprotect(token);
                    if (!Guid.TryParseExact(raw, "N", out customerId)) return Results.BadRequest(new { error = "Invalid token." });
                }
                catch
                {
                    return Results.BadRequest(new { error = "Invalid token." });
                }

                await using var db = await dbFactory.CreateDbContextAsync(ct);
                var customer = await db.Customers.IgnoreQueryFilters()
                    .FirstOrDefaultAsync(c => c.Id == customerId, ct);
                if (customer is null) return Results.NotFound();

                if (!customer.ReviewEmailsOptOut)
                {
                    customer.ReviewEmailsOptOut = true;
                    await db.SaveChangesAsync(ct);
                }

                return Results.Ok(new { optedOut = true });
            });

            // Moderacja — tylko admin. Zwraca wszystkie opinie (również ukryte) dla tenanta admina.
            api.MapGet("/admin/reviews", [Authorize(AuthenticationSchemes = ApiAuthSchemes)] async (
                IDbContextFactory<ApplicationDbContext> dbFactory,
                ITenantProvider tenantProvider,
                ClaimsPrincipal user,
                int? page,
                int? pageSize,
                CancellationToken ct) =>
            {
                if (!user.IsAdmin()) return Results.Forbid();

                var tenantId = tenantProvider.GetCurrentTenantId() ?? Guid.Empty;
                if (tenantId == Guid.Empty) return Results.BadRequest(new { error = "Tenant context required." });

                var take = Math.Clamp(pageSize ?? 50, 1, 200);
                var skip = Math.Max(0, ((page ?? 1) - 1) * take);

                await using var db = await dbFactory.CreateDbContextAsync(ct);
                db.RequireTenant(tenantId);

                var items = await db.RentalReviews
                    .AsNoTracking()
                    .Where(r => r.TenantId == tenantId)
                    .OrderByDescending(r => r.CreatedAtUtc)
                    .Skip(skip).Take(take)
                    .Select(r => new SharedModels.AdminReviewDto
                    {
                        Id = r.Id,
                        RentalId = r.RentalId,
                        CustomerId = r.CustomerId,
                        CustomerName = r.Customer != null ? r.Customer.FullName : "Klient",
                        CustomerEmail = r.Customer != null ? r.Customer.Email : null,
                        QualityScore = r.QualityScore,
                        PriceScore = r.PriceScore,
                        ServiceScore = r.ServiceScore,
                        AverageScore = (r.QualityScore + r.PriceScore + r.ServiceScore) / 3.0,
                        Comment = r.Comment,
                        OwnerReply = r.OwnerReply,
                        OwnerReplyAtUtc = r.OwnerReplyAtUtc,
                        IsHidden = r.IsHidden,
                        CreatedAtUtc = r.CreatedAtUtc
                    })
                    .ToListAsync(ct);

                return Results.Ok(items);
            });

            // PUT /api/admin/reviews/{id}/visibility — ukryj/przywróć opinię.
            api.MapPut("/admin/reviews/{id:guid}/visibility", [Authorize(AuthenticationSchemes = ApiAuthSchemes)] async (
                IDbContextFactory<ApplicationDbContext> dbFactory,
                ITenantProvider tenantProvider,
                ClaimsPrincipal user,
                Guid id,
                SharedModels.UpdateReviewVisibilityRequest req,
                CancellationToken ct) =>
            {
                if (!user.IsAdmin()) return Results.Forbid();

                var tenantId = tenantProvider.GetCurrentTenantId() ?? Guid.Empty;
                if (tenantId == Guid.Empty) return Results.BadRequest(new { error = "Tenant context required." });

                await using var db = await dbFactory.CreateDbContextAsync(ct);
                db.RequireTenant(tenantId);

                var review = await db.RentalReviews
                    .FirstOrDefaultAsync(r => r.Id == id && r.TenantId == tenantId, ct);

                if (review is null) return Results.NotFound();

                review.IsHidden = req.IsHidden;
                await db.SaveChangesAsync(ct);
                return Results.NoContent();
            });

            // DELETE /api/admin/reviews/{id} — usunięcie opinii (np. obraźliwa).
            api.MapDelete("/admin/reviews/{id:guid}", [Authorize(AuthenticationSchemes = ApiAuthSchemes)] async (
                IDbContextFactory<ApplicationDbContext> dbFactory,
                ITenantProvider tenantProvider,
                ClaimsPrincipal user,
                Guid id,
                CancellationToken ct) =>
            {
                if (!user.IsAdmin()) return Results.Forbid();

                var tenantId = tenantProvider.GetCurrentTenantId() ?? Guid.Empty;
                if (tenantId == Guid.Empty) return Results.BadRequest(new { error = "Tenant context required." });

                await using var db = await dbFactory.CreateDbContextAsync(ct);
                db.RequireTenant(tenantId);

                var review = await db.RentalReviews
                    .FirstOrDefaultAsync(r => r.Id == id && r.TenantId == tenantId, ct);

                if (review is null) return Results.NotFound();

                var itemReviews = await db.RentalItemReviews
                    .Where(ir => ir.RentalReviewId == review.Id)
                    .ToListAsync(ct);
                if (itemReviews.Count > 0)
                {
                    db.RentalItemReviews.RemoveRange(itemReviews);
                }

                db.RentalReviews.Remove(review);
                await db.SaveChangesAsync(ct);
                return Results.NoContent();
            });
        }

        private static SharedModels.RentalReviewDto ToReviewDto(RentalReview r, string? customerAnonymized) => new()
        {
            Id = r.Id,
            RentalId = r.RentalId,
            TenantId = r.TenantId,
            CustomerName = customerAnonymized ?? (r.Customer != null ? AnonymizeName(r.Customer.FullName) : "Klient"),
            QualityScore = r.QualityScore,
            PriceScore = r.PriceScore,
            ServiceScore = r.ServiceScore,
            AverageScore = r.AverageScore,
            Comment = r.Comment,
            OwnerReply = r.OwnerReply,
            OwnerReplyAtUtc = r.OwnerReplyAtUtc,
            CreatedAtUtc = r.CreatedAtUtc
        };

        // Zwraca imię + pierwsza litera nazwiska — nie ujawniamy pełnych danych w publicznej liście.
        internal static string AnonymizeName(string? fullName)
        {
            if (string.IsNullOrWhiteSpace(fullName)) return "Klient";
            var parts = fullName.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 1) return parts[0];
            return $"{parts[0]} {parts[^1][..1]}.";
        }

        // Customer trust scoring — RODO-friendly (3 oceny, brak komentarzy).
        // Cross-tenant agregat: każdy admin widzi globalny TrustLevel klienta, ale szczegóły
        // (kto co wystawił) są ukryte; własne recenzje widoczne tylko dla wystawiającego tenant-a.
        private static void MapCustomerTrustEndpoints(IEndpointRouteBuilder api)
        {
            // POST /api/admin/customer-reviews — wystawia ocenę klienta po zwrocie sprzętu.
            api.MapPost("/admin/customer-reviews", [Authorize(AuthenticationSchemes = ApiAuthSchemes)] async (
                IDbContextFactory<ApplicationDbContext> dbFactory,
                ITenantProvider tenantProvider,
                ICustomerTrustCalculator trustCalc,
                ClaimsPrincipal user,
                SharedModels.CreateCustomerReviewRequest req,
                CancellationToken ct) =>
            {
                if (!user.IsAdmin()) return Results.Forbid();

                var tenantId = tenantProvider.GetCurrentTenantId() ?? Guid.Empty;
                if (tenantId == Guid.Empty) return Results.BadRequest(new { error = "Tenant context required." });

                if (req.TimelinessScore is < 0 or > 10
                    || req.ConditionScore is < 0 or > 10
                    || req.CommunicationScore is < 0 or > 10)
                {
                    return Results.BadRequest(new { error = "Scores must be between 0 and 10." });
                }

                await using var db = await dbFactory.CreateDbContextAsync(ct);

                var rental = await db.Rentals.IgnoreQueryFilters()
                    .FirstOrDefaultAsync(r => r.Id == req.RentalId, ct);
                if (rental is null || rental.TenantId != tenantId)
                {
                    return Results.NotFound(new { error = "Rental not found in current tenant." });
                }
                if (rental.Status != RentalStatus.Completed)
                {
                    return Results.BadRequest(new { error = "Customer rating only after rental is Completed." });
                }

                var alreadyExists = await db.CustomerReviews.IgnoreQueryFilters()
                    .AnyAsync(cr => cr.RentalId == req.RentalId, ct);
                if (alreadyExists)
                {
                    return Results.Conflict(new { error = "Customer review for this rental already exists." });
                }

                var review = new CustomerReview
                {
                    Id = Guid.NewGuid(),
                    TenantId = tenantId,
                    CustomerId = rental.CustomerId,
                    RentalId = rental.Id,
                    TimelinessScore = req.TimelinessScore,
                    ConditionScore = req.ConditionScore,
                    CommunicationScore = req.CommunicationScore,
                    CreatedAtUtc = DateTime.UtcNow
                };

                db.CustomerReviews.Add(review);
                await db.SaveChangesAsync(ct);

                // Recalc cache fields on Customer (cross-tenant)
                await trustCalc.RecalculateAsync(rental.CustomerId, ct);

                return Results.Created($"/api/admin/customer-reviews/{review.Id}", new { id = review.Id });
            });

            // GET /api/customers/me/trust — własny status klienta (auth'd, sam siebie).
            // Zwracamy TYLKO pozytywne/neutralne poziomy (Unverified ✅ i Good 🟢) razem z
            // licznikiem ukończonych wynajmów. Statusy negatywne (Watch, Restricted) są
            // mapowane na neutralny — klient nie widzi że jest pod obserwacją; gdyby zobaczył,
            // może to wpłynąć na decyzje biznesowe (RODO ma prawo wglądu na żądanie email-owe,
            // ale w UI ukrywamy by uniknąć szantażu/odejścia klienta).
            api.MapGet("/customers/me/trust", [Authorize(AuthenticationSchemes = ApiAuthSchemes)] async (
                IDbContextFactory<ApplicationDbContext> dbFactory,
                ClaimsPrincipal user,
                CancellationToken ct) =>
            {
                var customerId = user.GetCustomerId();
                if (customerId is null) return Results.Forbid();

                await using var db = await dbFactory.CreateDbContextAsync(ct);
                var customer = await db.Customers.IgnoreQueryFilters()
                    .AsNoTracking()
                    .FirstOrDefaultAsync(c => c.Id == customerId, ct);
                if (customer is null) return Results.NotFound();

                // Map negative statuses to neutral for client-facing view
                var publicLevel = customer.TrustLevel == CustomerTrustLevel.Good
                    ? CustomerTrustLevel.Good
                    : CustomerTrustLevel.Unverified;
                var (label, emoji) = TrustDescription(publicLevel);

                return Results.Ok(new SharedModels.CustomerTrustSummaryDto
                {
                    CustomerId = customer.Id,
                    TrustLevel = (int)publicLevel,
                    TrustLabel = label,
                    TrustEmoji = emoji,
                    CompletedRentals = customer.TrustCompletedRentalsCount,
                    AverageScore = customer.TrustAverageScore,
                    IncidentCount = 0,           // ukrywamy przed klientem
                    CalculatedAtUtc = customer.TrustLevelCalculatedAtUtc,
                    IsManualOverride = false     // ukrywamy przed klientem
                });
            });

            // GET /api/admin/customers/{id}/trust-summary — agregat zaufania (cross-tenant).
            api.MapGet("/admin/customers/{id:guid}/trust-summary", [Authorize(AuthenticationSchemes = ApiAuthSchemes)] async (
                IDbContextFactory<ApplicationDbContext> dbFactory,
                ClaimsPrincipal user,
                Guid id,
                CancellationToken ct) =>
            {
                if (!user.IsAdmin()) return Results.Forbid();

                await using var db = await dbFactory.CreateDbContextAsync(ct);

                var (tenantId, isSuperAdmin) = ResolveTenantContext(user);
                if (!isSuperAdmin)
                {
                    if (tenantId == Guid.Empty) return Results.Forbid();
                    var hasRelationship = await db.Customers.IgnoreQueryFilters()
                        .AnyAsync(c => c.Id == id &&
                            (c.TenantId == tenantId || db.Rentals.IgnoreQueryFilters()
                                .Any(r => r.CustomerId == c.Id && r.TenantId == tenantId)), ct);
                    if (!hasRelationship) return Results.NotFound();
                }

                var customer = await db.Customers.IgnoreQueryFilters()
                    .AsNoTracking()
                    .FirstOrDefaultAsync(c => c.Id == id, ct);
                if (customer is null) return Results.NotFound();

                var (label, emoji) = TrustDescription(customer.TrustLevel);
                return Results.Ok(new SharedModels.CustomerTrustSummaryDto
                {
                    CustomerId = customer.Id,
                    TrustLevel = (int)customer.TrustLevel,
                    TrustLabel = label,
                    TrustEmoji = emoji,
                    CompletedRentals = customer.TrustCompletedRentalsCount,
                    AverageScore = customer.TrustAverageScore,
                    IncidentCount = customer.TrustIncidentCount,
                    CalculatedAtUtc = customer.TrustLevelCalculatedAtUtc,
                    IsManualOverride = customer.TrustLevelManualOverride.HasValue
                });
            });

            // PATCH /api/admin/customers/{id}/trust-override — manual block / override.
            api.MapPatch("/admin/customers/{id:guid}/trust-override", [Authorize(AuthenticationSchemes = ApiAuthSchemes)] async (
                IDbContextFactory<ApplicationDbContext> dbFactory,
                ICustomerTrustCalculator trustCalc,
                ClaimsPrincipal user,
                Guid id,
                SharedModels.UpdateCustomerTrustOverrideRequest req,
                CancellationToken ct) =>
            {
                // Override jest globalny, więc tenantowy Owner/Employee nie może zmieniać
                // statusu używanego przez inne wypożyczalnie.
                if (!user.IsInRole(SportRental.Shared.Identity.RoleNames.SuperAdmin))
                    return Results.Forbid();

                await using var db = await dbFactory.CreateDbContextAsync(ct);
                var customer = await db.Customers.IgnoreQueryFilters()
                    .FirstOrDefaultAsync(c => c.Id == id, ct);
                if (customer is null) return Results.NotFound();

                if (req.TrustLevel is null)
                {
                    customer.TrustLevelManualOverride = null;
                    customer.TrustLevelManualReason = null;
                }
                else
                {
                    if (req.TrustLevel is < 0 or > 3)
                        return Results.BadRequest(new { error = "TrustLevel must be 0-3 (Unverified..Restricted)." });
                    customer.TrustLevelManualOverride = (CustomerTrustLevel)req.TrustLevel.Value;
                    customer.TrustLevelManualReason = string.IsNullOrWhiteSpace(req.Reason) ? null : req.Reason.Trim();
                }
                await db.SaveChangesAsync(ct);

                await trustCalc.RecalculateAsync(customer.Id, ct);
                return Results.NoContent();
            });
        }

        private static (string label, string emoji) TrustDescription(CustomerTrustLevel level) => level switch
        {
            CustomerTrustLevel.Good       => ("Bez szkód", "🟢"),
            CustomerTrustLevel.Watch      => ("Wymaga uwagi", "🟡"),
            CustomerTrustLevel.Restricted => ("Konto ograniczone", "🔴"),
            _                             => ("Zweryfikowany", "✅")
        };
    }
}
