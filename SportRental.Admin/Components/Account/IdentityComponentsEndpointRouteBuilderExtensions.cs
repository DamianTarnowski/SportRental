using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Http.Extensions;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Primitives;
using SportRental.Admin.Components.Account.Pages;
using SportRental.Admin.Components.Account.Pages.Manage;
using SportRental.Admin.Data;
using SportRental.Admin.Services.Auth;
using SportRental.Infrastructure;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;
using SportRental.Shared.Identity;
using SportRental.Shared.Legal;

namespace Microsoft.AspNetCore.Routing
{
    internal static class IdentityComponentsEndpointRouteBuilderExtensions
    {
        private const string LogoutFallbackUrl = "/Account/Login";

        private static string ResolveLogoutReturnUrl(string? returnUrl)
        {
            var candidate = SafeReturnUrl.ResolveLocal(returnUrl, LogoutFallbackUrl);
            return candidate.StartsWith("/Account/Logout", StringComparison.OrdinalIgnoreCase)
                ? LogoutFallbackUrl
                : candidate;
        }

        public static IEndpointConventionBuilder MapAdditionalIdentityEndpoints(this IEndpointRouteBuilder endpoints)
        {
            ArgumentNullException.ThrowIfNull(endpoints);

            var accountGroup = endpoints.MapGroup("/Account");

            accountGroup.MapPost("/PerformExternalLogin", (
                HttpContext context,
                [FromServices] SignInManager<ApplicationUser> signInManager,
                [FromForm] string provider,
                [FromForm] string returnUrl) =>
            {
                var safeReturnUrl = SafeReturnUrl.ResolveLocal(returnUrl);
                IEnumerable<KeyValuePair<string, StringValues>> query = [
                    new("ReturnUrl", safeReturnUrl),
                    new("Action", ExternalLogin.LoginCallbackAction)];

                var redirectUrl = UriHelper.BuildRelative(
                    context.Request.PathBase,
                    "/Account/ExternalLogin",
                    QueryString.Create(query));

                var properties = signInManager.ConfigureExternalAuthenticationProperties(provider, redirectUrl);
                return TypedResults.Challenge(properties, [provider]);
            });

            accountGroup.MapGet("/StartExternalLogin", (
                HttpContext context,
                [FromServices] SignInManager<ApplicationUser> signInManager,
                [FromQuery] string provider,
                [FromQuery] string? returnUrl,
                [FromQuery] string? termsVersion,
                [FromQuery] string? privacyVersion) =>
            {
                if (!string.Equals(termsVersion, LegalDocumentVersions.Terms, StringComparison.Ordinal) ||
                    !string.Equals(privacyVersion, LegalDocumentVersions.Privacy, StringComparison.Ordinal))
                {
                    return Results.BadRequest(new
                    {
                        error = "Przed utworzeniem konta zaakceptuj aktualne dokumenty prawne."
                    });
                }

                var safeReturnUrl = SafeReturnUrl.ResolveClient(returnUrl);
                IEnumerable<KeyValuePair<string, StringValues>> query = [
                    new("ReturnUrl", safeReturnUrl),
                    new("Action", ExternalLogin.LoginCallbackAction),
                    new("TermsVersion", LegalDocumentVersions.Terms),
                    new("PrivacyVersion", LegalDocumentVersions.Privacy)];

                var redirectUrl = UriHelper.BuildRelative(
                    context.Request.PathBase,
                    "/Account/ExternalLogin",
                    QueryString.Create(query));

                var properties = signInManager.ConfigureExternalAuthenticationProperties(provider, redirectUrl);
                return Results.Challenge(properties, [provider]);
            });

            accountGroup.MapPost("/Logout", async (
                HttpContext context,
                [FromServices] SignInManager<ApplicationUser> signInManager,
                [FromForm] string? returnUrl) =>
            {
                SportRental.Admin.Api.Endpoints.DeleteAccessTokenCookie(context);
                await signInManager.SignOutAsync();
                return TypedResults.LocalRedirect(ResolveLogoutReturnUrl(returnUrl));
            });

            // Przełączenie aktywnego kontekstu wypożyczalni przez SuperAdmina (podpisane cookie + AuditLog).
            accountGroup.MapPost("/SuperAdminSwitchTenant", async (
                HttpContext context,
                [FromServices] UserManager<ApplicationUser> userManager,
                [FromServices] SignInManager<ApplicationUser> signInManager,
                [FromServices] IDbContextFactory<ApplicationDbContext> dbFactory,
                [FromForm] Guid tenantId,
                [FromForm] string? returnUrl,
                CancellationToken ct) =>
            {
                if (tenantId == Guid.Empty)
                {
                    return Results.BadRequest(new { error = "Nieprawidłowy identyfikator wypożyczalni." });
                }

                var user = await userManager.GetUserAsync(context.User);
                if (user is null)
                {
                    return Results.Forbid();
                }

                if (!await userManager.IsInRoleAsync(user, RoleNames.SuperAdmin))
                {
                    return Results.Forbid();
                }

                await using var db = await dbFactory.CreateDbContextAsync(ct);
                db.EnableSystemCrossTenantAccess();

                var tenant = await db.Tenants
                    .IgnoreQueryFilters()
                    .AsNoTracking()
                    .FirstOrDefaultAsync(t => t.Id == tenantId, ct);
                if (tenant is null)
                {
                    return Results.NotFound(new { error = "Wybrana wypożyczalnia nie istnieje." });
                }

                user.TenantId = tenantId;
                var updateResult = await userManager.UpdateAsync(user);
                if (!updateResult.Succeeded)
                {
                    return Results.Problem("Nie udało się zaktualizować aktywnej wypożyczalni konta SuperAdmin.");
                }

                var existingClaims = await userManager.GetClaimsAsync(user);
                var staleTenantClaims = existingClaims.Where(c => c.Type == AuthClaims.TenantId).ToList();
                if (staleTenantClaims.Count > 0)
                {
                    await userManager.RemoveClaimsAsync(user, staleTenantClaims);
                }

                await signInManager.RefreshSignInAsync(user);

                db.AuditLogs.Add(new AuditLog
                {
                    Id = Guid.NewGuid(),
                    TenantId = tenantId,
                    Date = DateTime.UtcNow,
                    UserId = user.Id.ToString(),
                    UserGuid = user.Id,
                    Action = "SuperAdminSwitchTenant",
                    EntityType = "Tenant",
                    EntityId = tenantId,
                    Level = "Info",
                    Message = $"SuperAdmin ({user.Email}) przełączył aktywną wypożyczalnię na: {tenant.Name}"
                });
                await db.SaveChangesAsync(ct);

                var targetUrl = SafeReturnUrl.ResolveLocal(returnUrl, "/dashboard");
                return TypedResults.LocalRedirect(targetUrl);
            }).RequireAuthorization(policy => policy.RequireRole(RoleNames.SuperAdmin));

            accountGroup.MapGet("/Demo", async (
                HttpContext context,
                [FromServices] SignInManager<ApplicationUser> signInManager,
                [FromServices] DemoTenantSeeder seeder,
                [FromServices] ILoggerFactory loggerFactory,
                CancellationToken ct) =>
            {
                var log = loggerFactory.CreateLogger("DemoSignIn");
                try
                {
                    SportRental.Admin.Api.Endpoints.DeleteAccessTokenCookie(context);
                    await signInManager.SignOutAsync();
                    var demoUser = await seeder.CreateFreshAsync(ct);
                    await signInManager.SignInAsync(demoUser, isPersistent: false);
                    log.LogInformation("Demo sign-in OK for {Email}", demoUser.Email);
                    return TypedResults.LocalRedirect("~/");
                }
                catch (Exception ex)
                {
                    log.LogError(ex, "Demo sign-in failed");
                    return Results.Redirect("/Account/Login?demo=failed");
                }
            });

            var manageGroup = accountGroup.MapGroup("/Manage").RequireAuthorization();

            manageGroup.MapPost("/LinkExternalLogin", async (
                HttpContext context,
                [FromServices] SignInManager<ApplicationUser> signInManager,
                [FromForm] string provider) =>
            {
                await context.SignOutAsync(IdentityConstants.ExternalScheme);

                var redirectUrl = UriHelper.BuildRelative(
                    context.Request.PathBase,
                    "/Account/Manage/ExternalLogins",
                    QueryString.Create("Action", ExternalLogins.LinkLoginCallbackAction));

                var properties = signInManager.ConfigureExternalAuthenticationProperties(provider, redirectUrl, signInManager.UserManager.GetUserId(context.User));
                return TypedResults.Challenge(properties, [provider]);
            });

            var loggerFactory = endpoints.ServiceProvider.GetRequiredService<ILoggerFactory>();
            var downloadLogger = loggerFactory.CreateLogger("DownloadPersonalData");

            manageGroup.MapPost("/DownloadPersonalData", async (
                HttpContext context,
                [FromServices] UserManager<ApplicationUser> userManager,
                [FromServices] IDbContextFactory<ApplicationDbContext> dbFactory,
                CancellationToken ct) =>
            {
                var user = await userManager.GetUserAsync(context.User);
                if (user is null)
                {
                    return Results.NotFound($"Unable to load user with ID '{userManager.GetUserId(context.User)}'.");
                }

                var userId = await userManager.GetUserIdAsync(user);
                downloadLogger.LogInformation("User with ID '{UserId}' asked for their personal data.", userId);

                var personalData = new Dictionary<string, string?>();
                var personalDataProps = typeof(ApplicationUser).GetProperties().Where(
                    prop => Attribute.IsDefined(prop, typeof(PersonalDataAttribute)));
                foreach (var p in personalDataProps)
                {
                    personalData[p.Name] = p.GetValue(user)?.ToString();
                }

                personalData["TwoFactorEnabled"] = user.TwoFactorEnabled.ToString();
                personalData["AcceptedTermsVersion"] = user.AcceptedTermsVersion;
                personalData["AcknowledgedPrivacyVersion"] = user.AcknowledgedPrivacyVersion;

                var logins = await userManager.GetLoginsAsync(user);
                foreach (var l in logins)
                {
                    personalData[$"{l.LoginProvider} external login provider key"] = l.ProviderKey;
                }

                var claims = await userManager.GetClaimsAsync(user);
                var customerIdClaim = claims.FirstOrDefault(c => c.Type == AuthClaims.CustomerId)?.Value;
                if (Guid.TryParse(customerIdClaim, out var customerId) && customerId != Guid.Empty)
                {
                    await using var db = await dbFactory.CreateDbContextAsync(ct);
                    db.EnableSystemCrossTenantAccess();
                    var customer = await db.Customers
                        .IgnoreQueryFilters()
                        .AsNoTracking()
                        .FirstOrDefaultAsync(c => c.Id == customerId, ct);
                    if (customer is not null)
                    {
                        personalData["CustomerFullName"] = customer.FullName;
                        personalData["CustomerEmail"] = customer.Email;
                        personalData["CustomerPhoneNumber"] = customer.PhoneNumber;
                        personalData["CustomerAddress"] = customer.Address;
                        personalData["CustomerCompanyName"] = customer.CompanyName;
                        personalData["CustomerNip"] = customer.Nip;
                        var rentalsCount = await db.Rentals
                            .IgnoreQueryFilters()
                            .CountAsync(r => r.CustomerId == customerId, ct);
                        personalData["CustomerRentalsCount"] = rentalsCount.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    }
                }

                var fileBytes = JsonSerializer.SerializeToUtf8Bytes(personalData);
                return TypedResults.File(fileBytes, contentType: "application/json", fileDownloadName: "PersonalData.json");
            });

            return accountGroup;
        }
    }
}
