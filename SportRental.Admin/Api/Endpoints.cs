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
        // Accepts both JWT Bearer (WASM) and Identity cookie (Blazor Server).
        private const string ApiAuthSchemes = JwtBearerDefaults.AuthenticationScheme + ",Identity.Application";
        private const string GoogleCalendarStateProtectorPurpose = "GoogleCalendarOAuthState";

        /// <summary>
        /// Wyciąga (TenantId, IsSuperAdmin) z claims. Dla SuperAdmin TenantId może być
        /// pustym (Guid.Empty) — zwracamy IsSuperAdmin=true i caller ma prawo do cross-tenant.
        /// Dla zwykłego usera bez tenant claim zwracamy (Guid.Empty, false) — endpoint powinien
        /// zwrócić Forbid.
        /// </summary>
        private static (Guid TenantId, bool IsSuperAdmin) ResolveTenantContext(ClaimsPrincipal user)
        {
            var isSuper = user.IsInRole("SuperAdmin");
            var tid = user.FindFirst("tenant-id")?.Value;
            return (Guid.TryParse(tid, out var t) ? t : Guid.Empty, isSuper);
        }

        private static string GenerateSessionId()
        {
            Span<byte> buffer = stackalloc byte[32];
            RandomNumberGenerator.Fill(buffer);
            return Convert.ToBase64String(buffer).Replace("+", "-").Replace("/", "_").TrimEnd('=');
        }

        private static bool SessionIdEquals(string? a, string? b)
        {
            if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) return false;
            var ab = System.Text.Encoding.UTF8.GetBytes(a);
            var bb = System.Text.Encoding.UTF8.GetBytes(b);
            if (ab.Length != bb.Length) return false;
            return CryptographicOperations.FixedTimeEquals(ab, bb);
        }

        private static string ResolveClientReturnUrl(string? returnUrl)
            => SafeReturnUrl.ResolveClient(returnUrl);

        private static bool CanUseClientApplication(IEnumerable<string> roles) =>
            roles.Any(role =>
                string.Equals(role, RoleNames.Client, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(role, RoleNames.Owner, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(role, RoleNames.SuperAdmin, StringComparison.OrdinalIgnoreCase));

        private static Guid? ResolvePublicCatalogTenantId(
            HttpRequest request,
            Guid? explicitTenantId = null)
        {
            // Query string jest kanonicznym filtrem aktualnego WASM. Nagłówek zostaje
            // wyłącznie jako kompatybilny fallback dla starszych klientów ApiService.
            // Nie korzystamy tu z ITenantProvider, bo claim staffu jest zakresem
            // administracyjnym, a nie filtrem publicznego marketplace'u.
            if (explicitTenantId.HasValue)
                return explicitTenantId;

            return request.Headers.TryGetValue("X-Tenant-Id", out var headerValue) &&
                   Guid.TryParse(headerValue.ToString(), out var headerTenantId) &&
                   headerTenantId != Guid.Empty
                ? headerTenantId
                : null;
        }

        // SEC-009: nazwa HttpOnly cookie z tokenem dostępu dla WASM.
        // SEC-020: prefix __Host- gwarantuje że cookie jest tylko z Secure + Path=/ + bez Domain
        // (browser odrzuci cookie z tym prefixem jeśli serwer próbuje obejść te wymagania).
        public const string AccessTokenCookieName = "__Host-sr_access_token";

        // SEC-009: zapisuje JWT w HttpOnly cookie (zamiast oddawać go klientowi do localStorage).
        //
        // Client produkcyjny jest same-site pod /_client. Lokalne porty localhost również
        // są same-site, więc Lax ogranicza CSRF bez psucia standalone WASM w dev.
        private static void WriteAccessTokenCookie(HttpContext httpContext, string token, DateTime expiresAtUtc)
        {
            httpContext.Response.Cookies.Append(AccessTokenCookieName, token, new CookieOptions
            {
                HttpOnly = true,
                Secure = true,
                SameSite = SameSiteMode.Lax,
                Expires = expiresAtUtc,
                Path = "/"
            });
        }

        internal static void DeleteAccessTokenCookie(HttpContext httpContext)
        {
            httpContext.Response.Cookies.Delete(AccessTokenCookieName, new CookieOptions
            {
                HttpOnly = true,
                Secure = true,
                SameSite = SameSiteMode.Lax,
                Path = "/"
            });
        }

        private static async Task SendEmailConfirmationLinkBestEffortAsync(
            ApplicationUser user,
            string email,
            UserManager<ApplicationUser> userManager,
            IEmailSender<ApplicationUser> emailSender,
            IConfiguration configuration,
            ILogger logger,
            IHostEnvironment? environment = null,
            HttpContext? httpContext = null)
        {
            try
            {
                var code = await userManager.GenerateEmailConfirmationTokenAsync(user);
                var encodedCode = WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(code));
                var applicationBaseUrl = environment is not null &&
                                         ClientAppUrlResolver.TryResolveSecurityBaseUrl(
                                             configuration,
                                             environment,
                                             httpContext,
                                             out var resolvedBaseUrl)
                    ? resolvedBaseUrl
                    : ClientAppUrlResolver.ResolveApplicationBaseUrl(configuration);
                var confirmationUrl = QueryHelpers.AddQueryString(
                    $"{applicationBaseUrl}/Account/ConfirmEmail",
                    new Dictionary<string, string?>
                    {
                        ["userId"] = user.Id.ToString(),
                        ["code"] = encodedCode,
                        ["returnUrl"] = "/login?emailConfirmed=true"
                    });

                await emailSender.SendConfirmationLinkAsync(
                    user,
                    email,
                    HtmlEncoder.Default.Encode(confirmationUrl));
            }
            catch (Exception ex)
            {
                // Konto już istnieje i użytkownik może użyć standardowego resend flow.
                // Nie logujemy tokenu ani adresu email.
                logger.LogError(ex, "Nie udało się wysłać linku potwierdzającego dla użytkownika {UserId}.", user.Id);
            }
        }

        private static string FormatPublicBusinessHours(
            BusinessHoursSchedule? schedule,
            IReadOnlyCollection<BusinessHoursException> upcomingExceptions)
        {
            static int DayOrder(DayOfWeek day) => day == DayOfWeek.Sunday ? 7 : (int)day;
            static string DayLabel(DayOfWeek day) => day switch
            {
                DayOfWeek.Monday => "Pn",
                DayOfWeek.Tuesday => "Wt",
                DayOfWeek.Wednesday => "Śr",
                DayOfWeek.Thursday => "Cz",
                DayOfWeek.Friday => "Pt",
                DayOfWeek.Saturday => "Sb",
                DayOfWeek.Sunday => "Nd",
                _ => day.ToString()
            };

            string regular;
            if (schedule is null || schedule.Days.Count == 0)
            {
                regular = "Codziennie: 08:00–20:00";
            }
            else
            {
                var days = Enum.GetValues<DayOfWeek>()
                    .OrderBy(DayOrder)
                    .Select(dayOfWeek =>
                    {
                        var day = schedule.Days.FirstOrDefault(value => value.DayOfWeek == dayOfWeek);
                        if (day is null || day.IsClosed || !day.OpenFrom.HasValue || !day.OpenTo.HasValue)
                            return $"{DayLabel(dayOfWeek)}: zamknięte";

                        return $"{DayLabel(dayOfWeek)}: {day.OpenFrom.Value:HH\\:mm}–{day.OpenTo.Value:HH\\:mm}";
                    });
                regular = string.Join("; ", days);
            }

            if (upcomingExceptions.Count == 0)
                return regular;

            var exceptions = upcomingExceptions
                .OrderBy(exception => exception.Date)
                .Take(8)
                .Select(exception =>
                {
                    var reasonSuffix = string.IsNullOrWhiteSpace(exception.Reason)
                        ? string.Empty
                        : $" ({exception.Reason.Trim()})";
                    if (exception.IsClosed)
                        return $"{exception.Date:dd.MM}: zamknięte{reasonSuffix}";
                    if (exception.CustomOpen.HasValue && exception.CustomClose.HasValue)
                        return $"{exception.Date:dd.MM}: {exception.CustomOpen.Value:HH\\:mm}–{exception.CustomClose.Value:HH\\:mm}{reasonSuffix}";
                    return $"{exception.Date:dd.MM}: otwarte cały dzień{reasonSuffix}";
                });

            return $"{regular}. Wyjątki: {string.Join("; ", exceptions)}";
        }

        // Helper to convert relative URLs to absolute URLs
        private static string? ToAbsoluteUrl(string? relativeUrl, HttpRequest request)
        {
            if (string.IsNullOrWhiteSpace(relativeUrl))
                return relativeUrl;

            // Starsze rekordy mogą zawierać mały, wbudowany podgląd zamiast ścieżki
            // do blobu. Nie wolno poprzedzać data URI hostem (powstawał URL 14 kB i 414).
            // Dopuszczamy wyłącznie raster base64; SVG i pozostałe schematy data są
            // odrzucane, bo nie są potrzebne dla zdjęć produktów.
            if (relativeUrl.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                const int maxInlineImageUrlLength = 2 * 1024 * 1024;
                var isAllowedRaster =
                    relativeUrl.StartsWith("data:image/jpeg;base64,", StringComparison.OrdinalIgnoreCase) ||
                    relativeUrl.StartsWith("data:image/jpg;base64,", StringComparison.OrdinalIgnoreCase) ||
                    relativeUrl.StartsWith("data:image/png;base64,", StringComparison.OrdinalIgnoreCase) ||
                    relativeUrl.StartsWith("data:image/webp;base64,", StringComparison.OrdinalIgnoreCase) ||
                    relativeUrl.StartsWith("data:image/gif;base64,", StringComparison.OrdinalIgnoreCase);

                return isAllowedRaster && relativeUrl.Length <= maxInlineImageUrlLength
                    ? relativeUrl
                    : null;
            }
            
            // Already absolute URL
            if (relativeUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                relativeUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                return relativeUrl;
            
            // Build absolute URL from request
            var baseUrl = $"{request.Scheme}://{request.Host}";
            return relativeUrl.StartsWith("/") 
                ? $"{baseUrl}{relativeUrl}" 
                : $"{baseUrl}/{relativeUrl}";
        }

        public static IEndpointRouteBuilder MapSportRentalApi(this IEndpointRouteBuilder app)
        {
            // Anonimowy link do umowy chroniony integralnym, nieprzewidywalnym tokenem.
            app.MapGet("/c/{token}", [AllowAnonymous] async (
                string token,
                IDbContextFactory<ApplicationDbContext> dbFactory,
                IFileStorage storage,
                IContractAccessLinkService contractLinks) =>
            {
                if (!contractLinks.TryResolveRentalId(token, out var rentalId))
                    return Results.NotFound("Umowa nie została znaleziona.");

                await using var db = await dbFactory.CreateDbContextAsync();
                var rental = await db.Rentals
                    .IgnoreQueryFilters()
                    .AsNoTracking()
                    .FirstOrDefaultAsync(r => r.Id == rentalId);

                if (rental == null || string.IsNullOrWhiteSpace(rental.ContractUrl))
                    return Results.NotFound("Umowa nie została znaleziona.");

                var sasUrl = await storage.GetPrivateReadUrlAsync(
                    rental.ContractUrl, TimeSpan.FromMinutes(10));
                return Results.Redirect(sasUrl);
            }).RequireRateLimiting("api");
            
            var api = app.MapGroup("/api")
                .RequireCors() // Enable CORS for all API endpoints
                .RequireRateLimiting("api"); // SEC-006: 100 req/min/IP baseline

            // Krótkotrwały, podpisany kryptograficznie odczyt plików prywatnych (np. umów PDF)
            // dla lokalnych providerów IFileStorage (odpowiednik Azure Blob SAS URL).
            api.MapGet("/private-files/{token}", [AllowAnonymous] async (
                string token,
                HttpContext httpContext,
                IFileStorage storage,
                CancellationToken ct) =>
            {
                if (storage is not ILocalPrivateFileStorage localPrivateStorage)
                    return Results.NotFound();

                var readResult = await localPrivateStorage.ReadPrivateByTokenAsync(token, ct);
                if (readResult.Status == PrivateFileReadStatus.Forbidden)
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
                if (readResult.Status != PrivateFileReadStatus.Ok || readResult.Content == null)
                    return Results.NotFound();

                httpContext.Response.Headers.CacheControl = "private, no-store";
                httpContext.Response.Headers["X-Content-Type-Options"] = "nosniff";
                return Results.File(readResult.Content, readResult.ContentType);
            });
            
            // Auth endpoints
            MapAuthEndpoints(api);

            // Publiczne dane operatora i wersje dokumentów prawnych.
            MapLegalEndpoints(api);
            
            // Customer endpoints for WASM client
            MapCustomerEndpoints(api);

            // Rental review endpoints (public read, auth'd write by rental owner)
            MapReviewEndpoints(api);

            // Customer trust endpoints (admin-only — wystawia ocenę klienta po zwrocie)
            MapCustomerTrustEndpoints(api);

            MapCatalogAndTenantEndpoints(api);
            MapRentalsAndHoldsEndpoints(app, api);
            MapSitemapEndpoint(app);

            return app;
        }

        private static void MapSitemapEndpoint(IEndpointRouteBuilder app)
        {
            static (string BaseUrl, bool IsTrustedCanonical) ResolvePublicSeoBaseUrl(
                HttpContext httpContext,
                IConfiguration configuration,
                IHostEnvironment environment) =>
                ClientAppUrlResolver.TryResolveSecurityBaseUrl(configuration, environment, out var configured)
                    ? (configured.TrimEnd('/'), true)
                    : ($"{httpContext.Request.Scheme}://{httpContext.Request.Host.Value}".TrimEnd('/'), false);

            app.MapGet("/robots.txt", [AllowAnonymous] (
                HttpContext httpContext,
                IConfiguration configuration,
                IHostEnvironment environment) =>
            {
                var (baseUrl, isTrusted) = ResolvePublicSeoBaseUrl(httpContext, configuration, environment);
                var robots = string.Join('\n',
                [
                    "User-agent: *",
                    "Allow: /",
                    "Allow: /home",
                    "Allow: /products",
                    "Allow: /map",
                    "Allow: /reviews",
                    "Allow: /contact",
                    "Allow: /terms",
                    "Allow: /privacy",
                    "Disallow: /admin/",
                    "Disallow: /dashboard",
                    "Disallow: /Account/",
                    "Disallow: /api/",
                    "Disallow: /checkout",
                    "Disallow: /my-rentals",
                    "Disallow: /profile",
                    "Disallow: /guest-access",
                    "Disallow: /confirm/",
                    "Disallow: /ankieta/",
                    "Disallow: /reviews/opt-out",
                    "Disallow: /files/_private/",
                    "Disallow: /files/contracts/",
                    string.Empty,
                    $"Sitemap: {baseUrl}/sitemap.xml",
                    string.Empty
                ]);

                httpContext.Response.Headers.CacheControl = isTrusted
                    ? "public, max-age=3600"
                    : "private, no-store";
                return Results.Content(robots, "text/plain; charset=utf-8");
            }).RequireRateLimiting("api");

            app.MapGet("/sitemap.xml", [AllowAnonymous] async (
                HttpContext httpContext,
                IConfiguration configuration,
                IHostEnvironment environment,
                IDbContextFactory<ApplicationDbContext> dbFactory,
                CancellationToken ct) =>
            {
                var (baseUrl, isTrusted) = ResolvePublicSeoBaseUrl(httpContext, configuration, environment);

                var staticPaths = new[]
                {
                    "/",
                    "/home",
                    "/products",
                    "/map",
                    "/reviews",
                    "/contact",
                    "/terms",
                    "/privacy"
                };

                await using var db = await dbFactory.CreateDbContextAsync(ct);
                var productIds = await db.Products.IgnoreQueryFilters().AsNoTracking()
                    .Where(p => p.IsActive && !p.Disabled && !p.IsDeleted)
                    .Join(db.Tenants.IgnoreQueryFilters().AsNoTracking().Where(t => !t.IsDemo),
                        p => p.TenantId,
                        t => t.Id,
                        (p, _) => new { p.Id, p.CreatedAtUtc })
                    .OrderByDescending(p => p.CreatedAtUtc)
                    .Take(1000)
                    .ToListAsync(ct);

                var sb = new StringBuilder(4096);
                sb.AppendLine(@"<?xml version=""1.0"" encoding=""UTF-8""?>");
                sb.AppendLine(@"<urlset xmlns=""http://www.sitemaps.org/schemas/sitemap/0.9"">");

                foreach (var path in staticPaths)
                {
                    var escapedLoc = System.Security.SecurityElement.Escape($"{baseUrl}{path}");
                    sb.AppendLine("  <url>");
                    sb.Append("    <loc>").Append(escapedLoc).AppendLine("</loc>");
                    sb.AppendLine("    <changefreq>daily</changefreq>");
                    sb.AppendLine("  </url>");
                }

                foreach (var prod in productIds)
                {
                    var escapedLoc = System.Security.SecurityElement.Escape($"{baseUrl}/products/{prod.Id}");
                    sb.AppendLine("  <url>");
                    sb.Append("    <loc>").Append(escapedLoc).AppendLine("</loc>");
                    sb.Append("    <lastmod>").Append(prod.CreatedAtUtc.ToString("yyyy-MM-dd")).AppendLine("</lastmod>");
                    sb.AppendLine("    <changefreq>weekly</changefreq>");
                    sb.AppendLine("  </url>");
                }

                sb.AppendLine("</urlset>");
                httpContext.Response.Headers.CacheControl = isTrusted
                    ? "public, max-age=3600"
                    : "private, no-store";
                return Results.Content(sb.ToString(), "application/xml; charset=utf-8");
            }).RequireRateLimiting("api");
        }

        private static void MapLegalEndpoints(RouteGroupBuilder api)
        {
            api.MapGet("/legal/info", [AllowAnonymous] (IConfiguration configuration) =>
                Results.Ok(BuildLegalInfo(configuration)));
        }

        internal static LegalInfoDto BuildLegalInfo(IConfiguration configuration)
        {
            static string? ReadPublicValue(IConfiguration config, string key)
            {
                var value = config[key]?.Trim();
                return string.IsNullOrWhiteSpace(value) ? null : value;
            }

            var operatorName = ReadPublicValue(configuration, "Legal:OperatorName");
            var operatorAddress = ReadPublicValue(configuration, "Legal:OperatorAddress");
            var operatorNip = ReadPublicValue(configuration, "Legal:OperatorNip");
            var operatorKrs = ReadPublicValue(configuration, "Legal:OperatorKrs");
            var operatorEmail = ReadPublicValue(configuration, "Legal:OperatorEmail");
            var operatorPhone = ReadPublicValue(configuration, "Legal:OperatorPhone");

            return new LegalInfoDto
            {
                ServiceName = ReadPublicValue(configuration, "Legal:ServiceName") ?? "RentSpot",
                OperatorName = operatorName,
                OperatorAddress = operatorAddress,
                OperatorNip = operatorNip,
                OperatorKrs = operatorKrs,
                OperatorEmail = operatorEmail,
                OperatorPhone = operatorPhone,
                ComplaintsEmail = ReadPublicValue(configuration, "Legal:ComplaintsEmail") ?? operatorEmail,
                PrivacyEmail = ReadPublicValue(configuration, "Legal:PrivacyEmail") ?? operatorEmail,
                TermsVersion = LegalDocumentVersions.Terms,
                PrivacyVersion = LegalDocumentVersions.Privacy,
                EffectiveFromUtc = LegalDocumentVersions.EffectiveFromUtc,
                IsOperatorDataComplete =
                    operatorName is not null &&
                    operatorAddress is not null &&
                    operatorEmail is not null &&
                    operatorPhone is not null &&
                    (operatorNip is not null || operatorKrs is not null)
            };
        }
    }
}
