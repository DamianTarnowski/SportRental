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
        private static void MapAuthEndpoints(RouteGroupBuilder api)
        {
            var auth = api.MapGroup("/auth");

            auth.MapGet("/providers", [AllowAnonymous] async (
                SignInManager<ApplicationUser> signInManager) =>
                await GetAuthProvidersResultAsync(signInManager)).RequireRateLimiting("api");

            // Rejestracja tworzy konto i profil, ale pełna sesja Client powstaje dopiero
            // po potwierdzeniu skrzynki. Gość nadal może korzystać z osobnego guest flow.
            auth.MapPost("/register", [AllowAnonymous] async (
                RegisterRequest request,
                UserManager<ApplicationUser> userManager,
                RoleManager<IdentityRole<Guid>> roleManager,
                CustomerIdentityService customerIdentity,
                IEmailSender<ApplicationUser> emailSender,
                IConfiguration configuration,
                IWebHostEnvironment environment,
                HttpContext httpContext,
                ILoggerFactory loggerFactory) =>
            {
                if (!string.Equals(
                        request.AcceptedTermsVersion,
                        LegalDocumentVersions.Terms,
                        StringComparison.Ordinal) ||
                    !string.Equals(
                        request.AcknowledgedPrivacyVersion,
                        LegalDocumentVersions.Privacy,
                        StringComparison.Ordinal))
                {
                    return Results.BadRequest(new
                    {
                        error = "Przed rejestracją zaakceptuj aktualny regulamin i potwierdź zapoznanie się z polityką prywatności."
                    });
                }

                var validationError = PublicAuthInputValidator.ValidateRegister(
                    request.Email,
                    request.Password,
                    request.FullName,
                    request.PhoneNumber,
                    request.DocumentNumber);
                if (validationError is not null)
                    return Results.BadRequest(new { error = validationError });

                PublicAuthInputValidator.TryNormalizeEmail(request.Email, out var normalizedEmail);

                // Konto klienta publicznego jest globalne. Wybór wypożyczalni w katalogu
                // jest filtrem zakupowym i nie może przypinać tożsamości do jednego tenanta.
                Guid? tenantId = null;

                var candidateUser = new ApplicationUser
                {
                    UserName = normalizedEmail,
                    Email = normalizedEmail,
                    TenantId = tenantId,
                    EmailConfirmed = false,
                    AcceptedTermsVersion = LegalDocumentVersions.Terms,
                    AcknowledgedPrivacyVersion = LegalDocumentVersions.Privacy,
                    LegalAcceptedAtUtc = DateTime.UtcNow
                };

                // Walidacja polityki haseł PRZED sprawdzeniem istnienia konta, aby nie różnicować odpowiedzi.
                foreach (var passwordValidator in userManager.PasswordValidators)
                {
                    var pwdCheck = await passwordValidator.ValidateAsync(userManager, candidateUser, request.Password);
                    if (!pwdCheck.Succeeded)
                    {
                        var pwdErrors = string.Join(", ", pwdCheck.Errors.Select(e => e.Description));
                        return Results.BadRequest(new { error = pwdErrors });
                    }
                }

                // SEC: brak enumeracji kont — dla już istniejącego adresu zwracamy identyczną
                // strukturę HTTP 200 (wymagane potwierdzenie skrzynki), a jeśli konto nie było
                // jeszcze potwierdzone, ponawiamy wysyłkę linku aktywacyjnego w tle.
                var existingUser = await userManager.FindByEmailAsync(normalizedEmail);
                if (existingUser != null)
                {
                    if (!await userManager.IsEmailConfirmedAsync(existingUser))
                    {
                        await SendEmailConfirmationLinkBestEffortAsync(
                            existingUser,
                            normalizedEmail,
                            userManager,
                            emailSender,
                            configuration,
                            loggerFactory.CreateLogger("ClientRegistration"),
                            environment,
                            httpContext);
                    }

                    return Results.Ok(new
                    {
                        ExpiresIn = 0,
                        User = new
                        {
                            Id = Guid.NewGuid(),
                            Email = normalizedEmail,
                            TenantId = tenantId,
                            CustomerId = Guid.NewGuid(),
                            EmailConfirmed = false
                        },
                        EmailConfirmationRequired = true
                    });
                }

                var user = candidateUser;

                var result = await userManager.CreateAsync(user, request.Password);
                if (!result.Succeeded)
                {
                    var errors = string.Join(", ", result.Errors.Select(e => e.Description));
                    return Results.BadRequest(new { error = errors });
                }

                await Program.EnsureIdentityRolesAsync(roleManager);
                var roleResult = await userManager.AddToRoleAsync(user, RoleNames.Client);
                if (!roleResult.Succeeded)
                {
                    await userManager.DeleteAsync(user);
                    return Results.Json(
                        new { error = "Nie udało się utworzyć konta. Spróbuj ponownie." },
                        statusCode: StatusCodes.Status500InternalServerError);
                }

                Customer customer;
                try
                {
                    customer = await customerIdentity.GetOrCreateAsync(
                        user,
                        request.FullName,
                        request.PhoneNumber,
                        request.DocumentNumber);
                }
                catch (Exception ex)
                {
                    loggerFactory.CreateLogger("ClientRegistration")
                        .LogError(ex, "Nie udało się utworzyć profilu klienta dla użytkownika {UserId}.", user.Id);
                    await userManager.DeleteAsync(user);
                    return Results.Json(
                        new { error = "Nie udało się utworzyć konta. Spróbuj ponownie." },
                        statusCode: StatusCodes.Status500InternalServerError);
                }

                await SendEmailConfirmationLinkBestEffortAsync(
                    user,
                    normalizedEmail,
                    userManager,
                    emailSender,
                    configuration,
                    loggerFactory.CreateLogger("ClientRegistration"),
                    environment,
                    httpContext);

                return Results.Ok(new
                {
                    ExpiresIn = 0,
                    User = new
                    {
                        Id = user.Id,
                        Email = user.Email,
                        TenantId = tenantId,
                        CustomerId = customer.Id,
                        EmailConfirmed = false
                    },
                    EmailConfirmationRequired = true
                });
            }).RequireRateLimiting("auth");

            // Odpowiedź jest celowo identyczna dla konta nieistniejącego, już
            // potwierdzonego i oczekującego, aby endpoint nie ujawniał rejestru kont.
            auth.MapPost("/resend-confirmation", [AllowAnonymous] async (
                ResendEmailConfirmationRequest request,
                UserManager<ApplicationUser> userManager,
                IEmailSender<ApplicationUser> emailSender,
                IConfiguration configuration,
                IWebHostEnvironment environment,
                HttpContext httpContext,
                ILoggerFactory loggerFactory) =>
            {
                if (PublicAuthInputValidator.TryNormalizeEmail(request.Email, out var normalizedEmail))
                {
                    var user = await userManager.FindByEmailAsync(normalizedEmail);
                    if (user is not null && !await userManager.IsEmailConfirmedAsync(user))
                    {
                        await SendEmailConfirmationLinkBestEffortAsync(
                            user,
                            normalizedEmail,
                            userManager,
                            emailSender,
                            configuration,
                            loggerFactory.CreateLogger("ClientEmailConfirmation"),
                            environment,
                            httpContext);
                    }
                }

                return Results.Accepted(value: new
                {
                    message = "Jeśli konto oczekuje na potwierdzenie, wysłaliśmy nowy link."
                });
            }).RequireRateLimiting("auth");

            // Login endpoint — writes HttpOnly access-token cookie (SEC-009).
            auth.MapPost("/login", [AllowAnonymous] async (
                LoginRequest request,
                UserManager<ApplicationUser> userManager,
                SignInManager<ApplicationUser> signInManager,
                JwtTokenService jwt,
                CustomerIdentityService customerIdentity,
                HttpContext httpContext) =>
            {
                if (string.IsNullOrWhiteSpace(request.Email) || string.IsNullOrWhiteSpace(request.Password))
                {
                    return Results.BadRequest(new { error = "Email i hasło są wymagane" });
                }

                var user = await userManager.FindByEmailAsync(request.Email);
                if (user == null)
                {
                    return Results.BadRequest(new { error = "Nieprawidłowy email lub hasło" });
                }

                if (!await userManager.IsEmailConfirmedAsync(user))
                {
                    if (await userManager.IsLockedOutAsync(user))
                        return Results.BadRequest(new { error = "Konto zablokowane" });

                    // Status potwierdzenia ujawniamy dopiero po poprawnym haśle.
                    // SignInManager wykonuje RequireConfirmedAccount przed weryfikacją
                    // hasła, więc dla tego jednego stanu sprawdzamy je jawnie.
                    if (!await userManager.CheckPasswordAsync(user, request.Password))
                    {
                        if (userManager.SupportsUserLockout)
                            await userManager.AccessFailedAsync(user);
                        return Results.BadRequest(new { error = "Nieprawidłowy email lub hasło" });
                    }

                    if (userManager.SupportsUserLockout)
                        await userManager.ResetAccessFailedCountAsync(user);

                    return Results.Json(
                        new
                        {
                            error = "Potwierdź adres e-mail przed zalogowaniem.",
                            code = "email_confirmation_required"
                        },
                        statusCode: StatusCodes.Status403Forbidden);
                }

                var result = await signInManager.PasswordSignInAsync(user, request.Password, isPersistent: false, lockoutOnFailure: true);
                if (!result.Succeeded)
                {
                    if (result.IsLockedOut)
                        return Results.BadRequest(new { error = "Konto zablokowane" });
                    return Results.BadRequest(new { error = "Nieprawidłowy email lub hasło" });
                }

                var roles = await userManager.GetRolesAsync(user);
                if (!CanUseClientApplication(roles))
                {
                    DeleteAccessTokenCookie(httpContext);
                    await signInManager.SignOutAsync();
                    return Results.Json(
                        new { error = "To konto nie ma dostępu do aplikacji klienta.", code = "client_access_denied" },
                        statusCode: StatusCodes.Status403Forbidden);
                }

                var customer = await customerIdentity.GetOrCreateAsync(user);

                var token = jwt.CreateUserToken(user, user.TenantId ?? Guid.Empty, roles, customer.Id);
                WriteAccessTokenCookie(httpContext, token.AccessToken, token.ExpiresAtUtc);

                return Results.Ok(new
                {
                    ExpiresIn = (int)(token.ExpiresAtUtc - DateTime.UtcNow).TotalSeconds,
                    User = new
                    {
                        Id = user.Id,
                        Email = user.Email,
                        TenantId = user.TenantId,
                        CustomerId = customer.Id
                    }
                });
            }).RequireRateLimiting("auth");

            // Krótki JWT w HttpOnly cookie może wygasnąć podczas dłuższej sesji WASM.
            // Ważna sesyjna cookie Identity po ponownym sprawdzeniu konta wystawia nowy
            // token. Owner i SuperAdmin mogą używać tej samej aplikacji klienckiej w trybie
            // podglądu/testu; guest-session celowo nie ma tej ścieżki i pozostaje ograniczona do 48 h.
            auth.MapPost("/refresh", [AllowAnonymous] async (
                UserManager<ApplicationUser> userManager,
                JwtTokenService jwt,
                CustomerIdentityService customerIdentity,
                HttpContext httpContext) =>
            {
                // Cookie handler redirects its challenge to /Account/Login. Refresh jest jednak
                // endpointem API, więc brak sesji musi kończyć się czystym 401 bez HTML/redirectu.
                // Uwierzytelniamy jawnie wyłącznie Identity cookie: sam JWT klienta nie może
                // przedłużać własnej sesji po wygaśnięciu lub usunięciu cookie Identity.
                var identityAuthentication = await httpContext.AuthenticateAsync(
                    IdentityConstants.ApplicationScheme);
                if (!identityAuthentication.Succeeded ||
                    identityAuthentication.Principal?.Identity?.IsAuthenticated != true)
                {
                    return Results.Unauthorized();
                }

                var user = await userManager.GetUserAsync(identityAuthentication.Principal);
                if (user is null || !await userManager.IsEmailConfirmedAsync(user) || await userManager.IsLockedOutAsync(user))
                    return Results.Forbid();

                var roles = await userManager.GetRolesAsync(user);
                if (!CanUseClientApplication(roles))
                    return Results.Forbid();

                var customer = await customerIdentity.GetOrCreateAsync(user);
                var token = jwt.CreateUserToken(
                    user,
                    user.TenantId ?? Guid.Empty,
                    roles,
                    customer.Id);
                WriteAccessTokenCookie(httpContext, token.AccessToken, token.ExpiresAtUtc);

                return Results.Ok(new
                {
                    ExpiresIn = (int)(token.ExpiresAtUtc - DateTime.UtcNow).TotalSeconds
                });
            }).RequireRateLimiting("session");

            // Jawny hand-off z panelu partnera do bundlowanego WASM. Najpierw wystawiamy
            // klientowy JWT w HttpOnly cookie, a dopiero potem przekierowujemy do /_client,
            // dzięki czemu aplikacja nie odbija Ownera/SuperAdmina z powrotem do /Account/Login.
            auth.MapGet("/client-preview", [Authorize(
                AuthenticationSchemes = "Identity.Application",
                Roles = RoleNames.Owner + "," + RoleNames.SuperAdmin)] async (
                string? returnUrl,
                UserManager<ApplicationUser> userManager,
                JwtTokenService jwt,
                CustomerIdentityService customerIdentity,
                HttpContext httpContext) =>
            {
                var user = await userManager.GetUserAsync(httpContext.User);
                if (user is null || !await userManager.IsEmailConfirmedAsync(user) || await userManager.IsLockedOutAsync(user))
                    return Results.Forbid();

                var roles = await userManager.GetRolesAsync(user);
                var customer = await customerIdentity.GetOrCreateAsync(user);
                var token = jwt.CreateUserToken(
                    user,
                    user.TenantId ?? Guid.Empty,
                    roles,
                    customer.Id);
                WriteAccessTokenCookie(httpContext, token.AccessToken, token.ExpiresAtUtc);

                return Results.Redirect(ResolveClientReturnUrl(returnUrl));
            }).RequireRateLimiting("session");

            // Guest session — anonymous checkout path: always creates an isolated Customer
            // and issues a short-lived JWT bound only to that new customer-id.
            auth.MapPost("/guest-session", [AllowAnonymous] async (
                GuestSessionRequest request,
                UserManager<ApplicationUser> userManager,
                JwtTokenService jwt,
                IDbContextFactory<ApplicationDbContext> dbFactory,
                HttpContext httpContext,
                CancellationToken ct) =>
            {
                var validationError = PublicAuthInputValidator.ValidateGuestSession(
                    request.Email,
                    request.FullName,
                    request.PhoneNumber,
                    request.Address,
                    request.DocumentNumber,
                    request.Notes,
                    request.CompanyName,
                    request.Nip);
                if (validationError is not null)
                    return Results.BadRequest(new { error = validationError });

                PublicAuthInputValidator.TryNormalizeEmail(request.Email, out var normalizedEmail);
                SportRental.Shared.Validation.PolishNipValidator.TryNormalize(request.Nip, out var normalizedNip);
                var normalizedCompanyName = string.IsNullOrWhiteSpace(request.CompanyName) ? null : request.CompanyName.Trim();

                // If user already has a registered account, force login (don't let attacker short-circuit with guest flow).
                var existingUser = await userManager.FindByEmailAsync(normalizedEmail);
                if (existingUser != null)
                {
                    return Results.Conflict(new { error = "Masz już konto — zaloguj się, aby kontynuować." });
                }

                await using var db = await dbFactory.CreateDbContextAsync(ct);

                // Nigdy nie wznawiamy profilu po samym e-mailu. Adres nie jest tu
                // zweryfikowany, więc ponowne użycie rekordu ujawniłoby historię i umowy.
                // Profil gościa jest globalny; X-Tenant-Id jest niezaufanym filtrem katalogu,
                // a nie źródłem zakresu tożsamości.
                var customer = new Customer
                {
                    Id = Guid.NewGuid(),
                    TenantId = Guid.Empty,
                    FullName = request.FullName.Trim(),
                    Email = normalizedEmail,
                    PhoneNumber = request.PhoneNumber?.Trim(),
                    Address = request.Address?.Trim(),
                    DocumentNumber = request.DocumentNumber?.Trim(),
                    CompanyName = normalizedCompanyName,
                    Nip = normalizedNip,
                    CreatedAtUtc = DateTime.UtcNow
                };
                db.Customers.Add(customer);
                await db.SaveChangesAsync(ct);

                var token = jwt.CreateGuestToken(customer.Id, Guid.Empty, customer.Email ?? normalizedEmail);
                WriteAccessTokenCookie(httpContext, token.AccessToken, token.ExpiresAtUtc);

                return Results.Ok(new
                {
                    ExpiresIn = (int)(token.ExpiresAtUtc - DateTime.UtcNow).TotalSeconds,
                    CustomerId = customer.Id,
                    Email = customer.Email,
                    FullName = customer.FullName
                });
            }).RequireRateLimiting("auth");

            // Gość nie ma hasła ani odnawialnej sesji. Po wygaśnięciu cookie może
            // odzyskać dostęp wyłącznie przez jednorazowy link wysłany na adres użyty
            // w zamówieniu i po podaniu publicznego numeru tego zamówienia.
            auth.MapPost("/guest-order-access/request", [AllowAnonymous] async (
                GuestOrderAccessRequest request,
                IDbContextFactory<ApplicationDbContext> dbFactory,
                SportRental.Admin.Services.Email.IEmailSender emailSender,
                IConfiguration configuration,
                IWebHostEnvironment environment,
                HttpContext httpContext,
                ILoggerFactory loggerFactory,
                CancellationToken ct) =>
            {
                if (!PublicAuthInputValidator.TryNormalizeEmail(request.Email, out var normalizedEmail))
                    return Results.BadRequest(new { error = "Podaj poprawny adres e-mail." });

                var orderNumber = request.OrderNumber?.Trim().ToUpperInvariant() ?? string.Empty;
                if (!System.Text.RegularExpressions.Regex.IsMatch(
                        orderNumber,
                        "^(RS|TW)-[0-9]{8}-[A-F0-9]{8}$",
                        System.Text.RegularExpressions.RegexOptions.CultureInvariant))
                {
                    return Results.BadRequest(new { error = "Podaj poprawny numer zamówienia, np. RS-20260710-ABC12345." });
                }

                const string genericMessage =
                    "Jeżeli dane pasują do zamówienia gościa, wysłaliśmy jednorazowy link dostępu.";
                await using var db = await dbFactory.CreateDbContextAsync(ct);
                if (orderNumber.StartsWith("TW-", StringComparison.Ordinal))
                {
                    var purchase = await db.SaleOrders.IgnoreQueryFilters().AsNoTracking().Include(candidate => candidate.Customer)
                        .FirstOrDefaultAsync(candidate => candidate.Number == orderNumber && candidate.CustomerId != null &&
                            candidate.BuyerEmail != null && candidate.BuyerEmail.ToLower() == normalizedEmail.ToLower(), ct);
                    if (purchase is { CustomerId: { } buyerId, Customer: { } buyer })
                        await SendGuestAccessAsync(db, emailSender, configuration, environment, httpContext, loggerFactory,
                            new(buyerId, buyer.FullName, normalizedEmail, purchase.Number, null, purchase.Id), ct);
                    return Results.Accepted(value: new { message = genericMessage });
                }

                var order = await db.MarketplaceOrders
                    .IgnoreQueryFilters()
                    .AsNoTracking()
                    .Include(candidate => candidate.Customer)
                    .Include(candidate => candidate.CheckoutSession)
                    .FirstOrDefaultAsync(candidate => candidate.OrderNumber == orderNumber, ct);
                var immutableOrderEmail = order?.CustomerEmailSnapshot;
                if (string.IsNullOrWhiteSpace(immutableOrderEmail) &&
                    !string.IsNullOrWhiteSpace(order?.CheckoutSession?.PayloadJson))
                {
                    try
                    {
                        immutableOrderEmail = System.Text.Json.JsonSerializer
                            .Deserialize<Payments.CheckoutRentalPayload>(order.CheckoutSession.PayloadJson)
                            ?.Customer.Email;
                    }
                    catch (System.Text.Json.JsonException)
                    {
                        immutableOrderEmail = null;
                    }
                }
                if (order?.Customer is null ||
                    !string.Equals(
                        immutableOrderEmail?.Trim(),
                        normalizedEmail,
                        StringComparison.OrdinalIgnoreCase))
                {
                    return Results.Accepted(value: new { message = genericMessage });
                }

                await SendGuestAccessAsync(db, emailSender, configuration, environment, httpContext, loggerFactory,
                    new(order.CustomerId, order.Customer.FullName, normalizedEmail, order.OrderNumber, order.Id, null), ct);
                return Results.Accepted(value: new { message = genericMessage });
            }).RequireRateLimiting("auth");

            auth.MapPost("/guest-order-access/redeem", [AllowAnonymous] async (
                GuestOrderAccessRedeemRequest request,
                IDbContextFactory<ApplicationDbContext> dbFactory,
                JwtTokenService jwt,
                HttpContext httpContext,
                CancellationToken ct) =>
            {
                var rawToken = request.Token?.Trim();
                if (string.IsNullOrWhiteSpace(rawToken) || rawToken.Length is < 32 or > 128)
                    return Results.BadRequest(new { error = "Link dostępu jest nieprawidłowy lub wygasł." });

                var tokenHash = Convert.ToHexString(
                    SHA256.HashData(Encoding.UTF8.GetBytes(rawToken))).ToLowerInvariant();

                var (redeemError, redeemedCustomer, redeemedAtUtc) = await PostgresSerializationRetry.ExecuteConditionalAsync<(IResult? Error, Customer? Customer, DateTime NowUtc)>(
                    dbFactory,
                    async (txDb, _, innerCt) =>
                    {
                        var accessToken = await txDb.GuestOrderAccessTokens
                            .IgnoreQueryFilters()
                            .Include(token => token.Customer)
                            .Include(token => token.MarketplaceOrder)
                            .Include(token => token.SaleOrder)
                            .FirstOrDefaultAsync(token => token.TokenHash == tokenHash, innerCt);
                        var nowUtc = DateTime.UtcNow;
                        if (accessToken?.Customer is null ||
                            (accessToken.MarketplaceOrder?.CustomerId ?? accessToken.SaleOrder?.CustomerId) != accessToken.CustomerId ||
                            accessToken.UsedAtUtc.HasValue ||
                            accessToken.ExpiresAtUtc <= nowUtc)
                        {
                            return ((Results.BadRequest(new { error = "Link dostępu jest nieprawidłowy lub wygasł." }), null, nowUtc), false);
                        }

                        var linkedIdentityAccountExists = await txDb.UserClaims.AnyAsync(
                            claim => claim.ClaimType == AuthClaims.CustomerId &&
                                     claim.ClaimValue == accessToken.CustomerId.ToString(),
                            innerCt);
                        if (linkedIdentityAccountExists)
                        {
                            accessToken.UsedAtUtc = nowUtc;
                            await txDb.SaveChangesAsync(innerCt);
                            return ((Results.BadRequest(new { error = "Link dostępu jest nieprawidłowy lub wygasł." }), null, nowUtc), true);
                        }

                        accessToken.UsedAtUtc = nowUtc;
                        await txDb.SaveChangesAsync(innerCt);
                        return ((null, accessToken.Customer, nowUtc), true);
                    },
                    cancellationToken: ct);

                if (redeemError is not null)
                    return redeemError;

                var customer = redeemedCustomer!;
                // Gość nigdy nie otrzymuje claimu tenant-id, nawet dla historycznych rekordów klienta powiązanych z wypożyczalnią.
                var guestToken = jwt.CreateGuestToken(
                    customer.Id,
                    Guid.Empty,
                    customer.Email ?? string.Empty);
                WriteAccessTokenCookie(httpContext, guestToken.AccessToken, guestToken.ExpiresAtUtc);

                return Results.Ok(new
                {
                    ExpiresIn = (int)(guestToken.ExpiresAtUtc - redeemedAtUtc).TotalSeconds,
                    CustomerId = customer.Id,
                    Email = customer.Email ?? string.Empty,
                    FullName = customer.FullName ?? "Klient"
                });
            }).RequireRateLimiting("auth");

            // SEC-009: logout — usuwa HttpOnly cookie z tokenem.
            auth.MapPost("/logout", [AllowAnonymous] async (
                HttpContext httpContext,
                SignInManager<ApplicationUser> signInManager) =>
            {
                DeleteAccessTokenCookie(httpContext);
                await signInManager.SignOutAsync();
                return Results.Ok();
            }).RequireRateLimiting("session");

            // Kończy logowanie zewnętrzne rozpoczęte z WASM. Identity obsługuje handshake
            // Google, a ten endpoint wystawia równoległą, HttpOnly sesję JWT dla /api/*.
            auth.MapGet("/external-complete", [Authorize(AuthenticationSchemes = "Identity.Application")] async (
                HttpContext httpContext,
                UserManager<ApplicationUser> userManager,
                SignInManager<ApplicationUser> signInManager,
                JwtTokenService jwt,
                CustomerIdentityService customerIdentity,
                string? returnUrl) =>
            {
                var user = await userManager.GetUserAsync(httpContext.User);
                if (user is null || string.IsNullOrWhiteSpace(user.Email) || await userManager.IsLockedOutAsync(user))
                    return Results.Redirect("/login");

                var roles = await userManager.GetRolesAsync(user);
                if (roles.Count == 0)
                {
                    await userManager.AddToRoleAsync(user, RoleNames.Client);
                    roles = await userManager.GetRolesAsync(user);
                }

                if (!CanUseClientApplication(roles))
                {
                    DeleteAccessTokenCookie(httpContext);
                    await signInManager.SignOutAsync();
                    return Results.Redirect("/login?error=client_access_denied");
                }

                var customer = await customerIdentity.GetOrCreateAsync(
                    user,
                    httpContext.User.FindFirstValue(ClaimTypes.Name));

                var token = jwt.CreateUserToken(user, user.TenantId ?? Guid.Empty, roles, customer.Id);
                WriteAccessTokenCookie(httpContext, token.AccessToken, token.ExpiresAtUtc);

                return Results.Redirect(ResolveClientReturnUrl(returnUrl));
            }).RequireRateLimiting("auth");

            // SEC-009: /auth/me — WASM pyta tu o stan uwierzytelnienia przy starcie
            // (bo token jest teraz w HttpOnly cookie i niedostępny z JS).
            // Tylko JwtBearer — żeby brak auth zwracał 401 (Identity.Application czaruje 302 do /Account/Login).
            auth.MapGet("/me", [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (ClaimsPrincipal user) =>
            {
                var id = user.FindFirst(ClaimTypes.NameIdentifier)?.Value;
                var email = user.FindFirst(ClaimTypes.Email)?.Value;
                var tenantIdStr = user.FindFirst("tenant-id")?.Value;
                var customerIdStr = user.FindFirst("customer-id")?.Value;
                var roles = user.FindAll(ClaimTypes.Role).Select(c => c.Value).ToArray();

                return Results.Ok(new
                {
                    Id = id,
                    Email = email,
                    TenantId = Guid.TryParse(tenantIdStr, out var tid) ? tid : (Guid?)null,
                    CustomerId = Guid.TryParse(customerIdStr, out var cid) ? cid : (Guid?)null,
                    Roles = roles
                });
            }).RequireRateLimiting("session");

            // Bezszumowy endpoint stanu sesji (200 OK dla gości i zalogowanych):
            // 1) sprawdza HttpOnly JWT cookie bez rzucania 401 w konsoli przeglądarki,
            // 2) przy wygasłym/brakującym JWT i aktywnej sesji Identity odnawia cookie JWT w tym samym żądaniu.
            auth.MapGet("/status", [AllowAnonymous] async (
                HttpContext httpContext,
                UserManager<ApplicationUser> userManager,
                JwtTokenService jwt,
                CustomerIdentityService customerIdentity) =>
            {
                var jwtAuth = await httpContext.AuthenticateAsync(JwtBearerDefaults.AuthenticationScheme);
                if (jwtAuth.Succeeded && jwtAuth.Principal?.Identity?.IsAuthenticated == true)
                {
                    var p = jwtAuth.Principal;
                    var email = p.FindFirst(ClaimTypes.Email)?.Value;
                    if (!string.IsNullOrWhiteSpace(email))
                    {
                        var id = p.FindFirst(ClaimTypes.NameIdentifier)?.Value;
                        var tenantIdStr = p.FindFirst("tenant-id")?.Value;
                        var customerIdStr = p.FindFirst("customer-id")?.Value;
                        var roles = p.FindAll(ClaimTypes.Role).Select(c => c.Value).ToArray();

                        return Results.Ok(new SportRental.Shared.Models.AuthStatusResponse(
                            Authenticated: true,
                            User: new SportRental.Shared.Models.AuthStatusUserDto(
                                Id: id,
                                Email: email,
                                TenantId: Guid.TryParse(tenantIdStr, out var tid) && tid != Guid.Empty ? tid : null,
                                CustomerId: Guid.TryParse(customerIdStr, out var cid) && cid != Guid.Empty ? cid : null,
                                Roles: roles)));
                    }
                }

                var identityAuth = await httpContext.AuthenticateAsync(IdentityConstants.ApplicationScheme);
                if (identityAuth.Succeeded && identityAuth.Principal?.Identity?.IsAuthenticated == true)
                {
                    var user = await userManager.GetUserAsync(identityAuth.Principal);
                    if (user is not null &&
                        !string.IsNullOrWhiteSpace(user.Email) &&
                        await userManager.IsEmailConfirmedAsync(user) &&
                        !await userManager.IsLockedOutAsync(user))
                    {
                        var roles = await userManager.GetRolesAsync(user);
                        if (CanUseClientApplication(roles))
                        {
                            var customer = await customerIdentity.GetOrCreateAsync(user);
                            var refreshed = jwt.CreateUserToken(
                                user,
                                user.TenantId ?? Guid.Empty,
                                roles,
                                customer.Id);
                            WriteAccessTokenCookie(httpContext, refreshed.AccessToken, refreshed.ExpiresAtUtc);

                            return Results.Ok(new SportRental.Shared.Models.AuthStatusResponse(
                                Authenticated: true,
                                User: new SportRental.Shared.Models.AuthStatusUserDto(
                                    Id: user.Id.ToString(),
                                    Email: user.Email,
                                    TenantId: user.TenantId is { } tid && tid != Guid.Empty ? tid : null,
                                    CustomerId: customer.Id != Guid.Empty ? customer.Id : null,
                                    Roles: roles.ToArray())));
                        }
                    }
                }

                return Results.Ok(new SportRental.Shared.Models.AuthStatusResponse(false, null));
            }).RequireRateLimiting("session");
        }

        internal static async Task<IResult> GetAuthProvidersResultAsync(SignInManager<ApplicationUser> signInManager)
        {
            var schemes = await signInManager.GetExternalAuthenticationSchemesAsync();
            return Results.Ok(new
            {
                google = schemes.Any(scheme =>
                    string.Equals(scheme.Name, "Google", StringComparison.OrdinalIgnoreCase))
            });
        }

        public sealed record GuestSessionRequest(
            string Email,
            string FullName,
            string? PhoneNumber,
            string? Address,
            string? DocumentNumber,
            string? Notes,
            string? CompanyName = null,
            string? Nip = null);

        private sealed record GuestAccessOrder(
            Guid CustomerId, string? CustomerName, string Email, string Number, Guid? MarketplaceOrderId, Guid? SaleOrderId);

        /// <summary>Unieważnia poprzednie linki klienta i wysyła nowy. Odmowa jest cicha, żeby nie zdradzać, czy zamówienie istnieje.</summary>
        private static async Task SendGuestAccessAsync(
            ApplicationDbContext db, SportRental.Admin.Services.Email.IEmailSender emailSender, IConfiguration configuration,
            IWebHostEnvironment environment, HttpContext httpContext, ILoggerFactory loggerFactory, GuestAccessOrder order, CancellationToken ct)
        {
            var linkedIdentityAccountExists = await db.UserClaims.AnyAsync(
                claim => claim.ClaimType == AuthClaims.CustomerId &&
                         claim.ClaimValue == order.CustomerId.ToString(),
                ct);
            if (linkedIdentityAccountExists)
            {
                // Nie obniżamy zabezpieczeń konta Identity do sesji gościa.
                // Właściciel konta korzysta ze zwykłego logowania/resetu hasła.
                return;
            }

            if (!ClientAppUrlResolver.TryResolveSecurityBaseUrl(
                    configuration,
                    environment,
                    httpContext,
                    out var clientBaseUrl))
            {
                loggerFactory.CreateLogger("GuestOrderAccess")
                    .LogError(
                        "Nie wysłano linku odzyskiwania: ustaw poprawny HTTPS App:PublicBaseUrl, ClientApp:PublicBaseUrl lub Admin:PublicBaseUrl");
                return;
            }

            var nowUtc = DateTime.UtcNow;
            var activeTokens = await db.GuestOrderAccessTokens
                .IgnoreQueryFilters()
                .Where(token => token.CustomerId == order.CustomerId &&
                                token.UsedAtUtc == null &&
                                token.ExpiresAtUtc > nowUtc)
                .ToListAsync(ct);
            foreach (var activeToken in activeTokens)
                activeToken.UsedAtUtc = nowUtc;

            var rawToken = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
            var tokenHash = Convert.ToHexString(
                SHA256.HashData(Encoding.UTF8.GetBytes(rawToken))).ToLowerInvariant();
            var remoteIp = httpContext.Connection.RemoteIpAddress?.ToString();
            db.GuestOrderAccessTokens.Add(new GuestOrderAccessToken
            {
                Id = Guid.NewGuid(),
                CustomerId = order.CustomerId,
                MarketplaceOrderId = order.MarketplaceOrderId,
                SaleOrderId = order.SaleOrderId,
                TokenHash = tokenHash,
                CreatedAtUtc = nowUtc,
                ExpiresAtUtc = nowUtc.AddMinutes(20),
                RequestedFromIp = remoteIp is { Length: > 64 } ? remoteIp[..64] : remoteIp
            });
            await db.SaveChangesAsync(ct);

            var accessUrl = $"{clientBaseUrl}/guest-access?token={Uri.EscapeDataString(rawToken)}";
            var encodedUrl = HtmlEncoder.Default.Encode(accessUrl);
            var encodedName = HtmlEncoder.Default.Encode(order.CustomerName ?? "Kliencie");
            var encodedOrderNumber = HtmlEncoder.Default.Encode(order.Number);

            try
            {
                await emailSender.SendEmailAsync(
                    order.Email,
                    $"Dostęp do zamówienia {order.Number}",
                    $"""
                    <p>Dzień dobry {encodedName},</p>
                    <p>otrzymaliśmy prośbę o dostęp do zamówienia <strong>{encodedOrderNumber}</strong>.</p>
                    <p><a href="{encodedUrl}">Otwórz moje zamówienia</a></p>
                    <p>Link jest jednorazowy i wygaśnie po 20 minutach. Jeżeli to nie Ty wysłałeś prośbę, zignoruj tę wiadomość.</p>
                    """);
            }
            catch (Exception ex)
            {
                loggerFactory.CreateLogger("GuestOrderAccess")
                    .LogError(ex, "Nie udało się wysłać linku odzyskiwania dla zamówienia {OrderNumber}", order.Number);
            }
        }

        public sealed record GuestOrderAccessRequest(string Email, string OrderNumber);
        public sealed record GuestOrderAccessRedeemRequest(string Token);
    }

    // DTOs for auth endpoints
    public record RegisterRequest(
        string Email,
        string Password,
        string? FullName,
        string? PhoneNumber,
        string? DocumentNumber,
        string? AcceptedTermsVersion = null,
        string? AcknowledgedPrivacyVersion = null);
    public record LoginRequest(string Email, string Password);
    public record ResendEmailConfirmationRequest(string Email);
}
