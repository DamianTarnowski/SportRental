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
        private static SharedModels.RentalTermsSummary BuildRentalTermsSummary(CompanyInfo? company)
        {
            var customTerms = company?.RegulationsText?.Trim();
            if (string.IsNullOrWhiteSpace(customTerms))
            {
                var fallbackContent = DefaultRentalRegulations.Content;
                return new SharedModels.RentalTermsSummary
                {
                    Title = "Standardowy regulamin wypożyczalni RentSpot",
                    Version = DefaultRentalRegulations.Version,
                    ContentHash = Convert.ToHexString(
                        SHA256.HashData(Encoding.UTF8.GetBytes(fallbackContent))).ToLowerInvariant(),
                    Content = fallbackContent,
                    UsesPlatformDefault = true
                };
            }

            var hash = Convert.ToHexString(
                SHA256.HashData(Encoding.UTF8.GetBytes(customTerms))).ToLowerInvariant();
            return new SharedModels.RentalTermsSummary
            {
                Title = string.IsNullOrWhiteSpace(company?.Name)
                    ? "Regulamin wypożyczalni"
                    : $"Regulamin wypożyczalni {company.Name}",
                Version = $"tenant-{hash[..16]}",
                ContentHash = hash,
                Content = customTerms,
                UsesPlatformDefault = false
            };
        }

        private static async Task<List<SharedModels.CheckoutRentalGroupRequest>> NormalizeCheckoutRentalGroupsAsync(
            SharedModels.CreateCheckoutSessionRequest request,
            ApplicationDbContext db,
            CancellationToken ct)
        {
            List<SharedModels.CheckoutRentalGroupRequest> groups;
            if (request.RentalGroups is { Count: > 0 })
            {
                groups = request.RentalGroups.ToList();
            }
            else
            {
                var legacyItems = request.Items ?? new List<SharedModels.CheckoutItem>();
                if (legacyItems.Count == 0)
                    throw new InvalidOperationException("Koszyk jest pusty.");

                var legacyProductIds = legacyItems.Select(item => item.ProductId).Distinct().ToList();
                var productTenants = await db.Products.IgnoreQueryFilters()
                    .Where(product => legacyProductIds.Contains(product.Id))
                    .Select(product => new { product.Id, product.TenantId })
                    .ToDictionaryAsync(product => product.Id, product => product.TenantId, ct);
                if (productTenants.Count != legacyProductIds.Count)
                    throw new InvalidOperationException("Co najmniej jeden produkt nie istnieje.");

                var groupedLegacy = legacyItems
                    .GroupBy(item => productTenants[item.ProductId])
                    .ToList();
                var isSingleLegacyTenant = groupedLegacy.Count == 1;
                groups = groupedLegacy
                    .Select(group => new SharedModels.CheckoutRentalGroupRequest(
                        group.Key,
                        request.StartDateUtc,
                        request.EndDateUtc,
                        group.ToList(),
                        request.RentalType,
                        request.HoursRented,
                        DiscountCode: isSingleLegacyTenant ? request.DiscountCode : null,
                        VoucherCode: isSingleLegacyTenant ? request.VoucherCode : null))
                    .ToList();
            }

            if (groups.Count == 0)
                throw new InvalidOperationException("Koszyk jest pusty.");
            if (groups.Count > 10)
                throw new InvalidOperationException("Jedno zamówienie może obejmować maksymalnie 10 wypożyczalni.");
            if (groups.Any(group => group.TenantId == Guid.Empty))
                throw new InvalidOperationException("Każda rezerwacja musi wskazywać wypożyczalnię.");
            if (groups.GroupBy(group => group.TenantId).Any(group => group.Count() > 1))
                throw new InvalidOperationException("Jedna wypożyczalnia może wystąpić tylko raz w zamówieniu.");
            if (groups.Any(group => group.Items is null || group.Items.Count == 0))
                throw new InvalidOperationException("Każda rezerwacja musi zawierać sprzęt.");
            if (groups.Any(group => group.StartDateUtc >= group.EndDateUtc))
                throw new InvalidOperationException("Data zakończenia musi być późniejsza od rozpoczęcia.");
            if (groups.Any(group => !PolishRentalTime.IsStartSafelyInFuture(group.StartDateUtc, DateTime.UtcNow)))
                throw new InvalidOperationException("Data rozpoczęcia musi być co najmniej 2 minuty w przyszłości.");

            var allItems = groups.SelectMany(group => group.Items).ToList();
            if (allItems.Count > 50)
                throw new InvalidOperationException("Jedno zamówienie może zawierać maksymalnie 50 produktów.");
            if (allItems.Any(item => item.Quantity <= 0) ||
                allItems.GroupBy(item => item.ProductId).Any(group => group.Count() > 1))
            {
                throw new InvalidOperationException("Pozycje koszyka są nieprawidłowe.");
            }

            var productIds = allItems.Select(item => item.ProductId).ToList();
            var actualProductTenants = await db.Products.IgnoreQueryFilters()
                .Where(product => productIds.Contains(product.Id))
                .Select(product => new { product.Id, product.TenantId })
                .ToDictionaryAsync(product => product.Id, product => product.TenantId, ct);
            if (actualProductTenants.Count != productIds.Count)
                throw new InvalidOperationException("Co najmniej jeden produkt nie istnieje.");

            foreach (var group in groups)
            {
                if (group.Items.Any(item => actualProductTenants[item.ProductId] != group.TenantId))
                    throw new InvalidOperationException("Produkt został przypisany do niewłaściwej wypożyczalni.");
            }

            return groups.OrderBy(group => group.TenantId).ToList();
        }

        // Checkout endpoints for Stripe redirect flow
        private static void MapCheckoutEndpoints(IEndpointRouteBuilder api)
        {
            var checkout = api.MapGroup("/checkout");

            // POST /api/checkout/create-session
            checkout.MapPost("/create-session", [Authorize(AuthenticationSchemes = ApiAuthSchemes)] async (
                IDbContextFactory<ApplicationDbContext> dbFactory,
                IConfiguration configuration,
                IWebHostEnvironment environment,
                HttpContext httpContext,
                Microsoft.Extensions.Options.IOptions<Payments.StripeOptions> stripeOptions,
                SportRental.Admin.Services.IBusinessHoursService businessHours,
                ClaimsPrincipal user,
                ILoggerFactory loggerFactory,
                SharedModels.CreateCheckoutSessionRequest request,
                CancellationToken ct) =>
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
                        error = "Przed płatnością zaakceptuj aktualny regulamin i potwierdź zapoznanie się z polityką prywatności."
                    });
                }

                if (request.RentalGroups is not { Count: > 0 })
                {
                    return Results.BadRequest(new
                    {
                        error = "Odśwież aplikację i zaakceptuj regulamin każdej wypożyczalni przed płatnością."
                    });
                }

                var customerId = user.GetCustomerId();
                if (!customerId.HasValue)
                    return Results.Forbid();
                if (request.CustomerId.HasValue && request.CustomerId.Value != customerId.Value)
                    return Results.NotFound();

                await using var db = await dbFactory.CreateDbContextAsync(ct);

                try
                {
                    var rentalGroups = await NormalizeCheckoutRentalGroupsAsync(request, db, ct);
                    var checkoutItems = rentalGroups.SelectMany(group => group.Items).ToList();
                    if (checkoutItems.Any(item => !item.HoldId.HasValue))
                        return Results.Conflict(new { error = "Rezerwacja produktów wygasła. Odśwież koszyk." });

                    // Każda wypożyczalnia ma własny termin i własne godziny pracy.
                    // Weryfikujemy wszystkie grupy przed przekierowaniem do Stripe.
                    foreach (var group in rentalGroups)
                    {
                        var window = await businessHours.ValidateRentalWindowAsync(
                            group.TenantId,
                            group.StartDateUtc,
                            group.EndDateUtc,
                            ct);
                        if (!window.IsValid)
                        {
                            return Results.BadRequest(new
                            {
                                error = window.Reason ?? "Wypożyczalnia jest zamknięta w wybranym terminie.",
                                tenantId = group.TenantId
                            });
                        }
                    }

                    var nowUtc = DateTime.UtcNow;
                    if (!user.IsInRole("GuestCustomer") &&
                        Guid.TryParse(user.FindFirstValue(ClaimTypes.NameIdentifier), out var applicationUserId))
                    {
                        var applicationUser = await db.Users
                            .FirstOrDefaultAsync(candidate => candidate.Id == applicationUserId, ct);
                        if (applicationUser is not null &&
                            (!string.Equals(applicationUser.AcceptedTermsVersion, LegalDocumentVersions.Terms, StringComparison.Ordinal) ||
                             !string.Equals(applicationUser.AcknowledgedPrivacyVersion, LegalDocumentVersions.Privacy, StringComparison.Ordinal) ||
                             applicationUser.LegalAcceptedAtUtc is null))
                        {
                            applicationUser.AcceptedTermsVersion = LegalDocumentVersions.Terms;
                            applicationUser.AcknowledgedPrivacyVersion = LegalDocumentVersions.Privacy;
                            applicationUser.LegalAcceptedAtUtc = nowUtc;
                        }
                    }

                    var holdIds = checkoutItems.Select(i => i.HoldId!.Value).Distinct().ToList();
                    var holds = await db.ReservationHolds.IgnoreQueryFilters()
                        .Where(h => holdIds.Contains(h.Id) && h.ExpiresAtUtc > nowUtc)
                        .ToListAsync(ct);
                    if (holds.Count != checkoutItems.Count)
                        return Results.Conflict(new { error = "Co najmniej jedna rezerwacja produktu wygasła." });

                    foreach (var group in rentalGroups)
                    {
                        foreach (var item in group.Items)
                        {
                            var hold = holds.SingleOrDefault(h => h.Id == item.HoldId);
                            if (hold is null || hold.TenantId != group.TenantId ||
                                hold.ProductId != item.ProductId || hold.Quantity != item.Quantity ||
                                Math.Abs((hold.StartDateUtc - group.StartDateUtc).TotalSeconds) > 1 ||
                                Math.Abs((hold.EndDateUtc - group.EndDateUtc).TotalSeconds) > 1)
                            {
                                return Results.Conflict(new { error = "Koszyk zmienił się po utworzeniu rezerwacji. Odśwież go." });
                            }

                            var ownedByCustomer = hold.CustomerId == customerId.Value;
                            var ownedBySession = SessionIdEquals(hold.SessionId, request.HoldSessionId);
                            if (!ownedByCustomer && !ownedBySession)
                                return Results.NotFound();
                        }
                    }

                    var computation = await Payments.PaymentCalculator.ComputeAsync(
                        Guid.Empty,
                        new SharedModels.PaymentQuoteRequest
                        {
                            RentalGroups = rentalGroups.Select(group => new SharedModels.RentalGroupQuoteRequest
                            {
                                TenantId = group.TenantId,
                                StartDateUtc = group.StartDateUtc,
                                EndDateUtc = group.EndDateUtc,
                                RentalType = group.RentalType,
                                HoursRented = group.HoursRented,
                                DiscountCode = group.DiscountCode,
                                VoucherCode = group.VoucherCode,
                                Items = group.Items.Select(item => new SharedModels.CreateRentalItem
                                {
                                    ProductId = item.ProductId,
                                    Quantity = item.Quantity
                                }).ToList()
                            }).ToList()
                        },
                        db,
                        ct);

                    var checkoutTenantIds = computation.Tenants.Select(group => group.TenantId).Distinct().ToList();
                    var checkoutTenants = await db.Tenants.IgnoreQueryFilters()
                        .AsNoTracking()
                        .Where(tenant => checkoutTenantIds.Contains(tenant.Id))
                        .Select(tenant => new
                        {
                            tenant.Id,
                            tenant.Name,
                            tenant.IsDemo,
                            tenant.StripeConnectedAccountId,
                            tenant.PlatformFeePercent
                        })
                        .ToDictionaryAsync(tenant => tenant.Id, ct);
                    var checkoutTenantNames = checkoutTenants.ToDictionary(kvp => kvp.Key, kvp => kvp.Value.Name);
                    var checkoutCompanyInfos = await db.CompanyInfos.IgnoreQueryFilters()
                        .AsNoTracking()
                        .Where(info => checkoutTenantIds.Contains(info.TenantId))
                        .ToDictionaryAsync(info => info.TenantId, ct);
                    var rentalTerms = checkoutTenantIds.ToDictionary(
                        id => id,
                        id => BuildRentalTermsSummary(checkoutCompanyInfos.GetValueOrDefault(id)));

                    // Checkout wymaga hasha dokumentu wyświetlonego przy wycenie
                    // osobno dla każdej wypożyczalni.
                    foreach (var group in rentalGroups)
                    {
                        var expectedHash = rentalTerms[group.TenantId].ContentHash;
                        if (!string.Equals(
                                group.AcceptedRegulationsHash,
                                expectedHash,
                                StringComparison.OrdinalIgnoreCase))
                        {
                            return Results.BadRequest(new
                            {
                                error = "Regulamin jednej z wypożyczalni zmienił się. Odśwież podsumowanie i zaakceptuj aktualną wersję.",
                                tenantId = group.TenantId
                            });
                        }
                    }

                    var customer = await db.Customers
                        .IgnoreQueryFilters()
                        .AsNoTracking()
                        .FirstOrDefaultAsync(c => c.Id == customerId.Value, ct);

                    if (customer is null)
                    {
                        return Results.BadRequest(new { error = "Customer not found." });
                    }

                    var stripe = stripeOptions.Value;
                    if (string.IsNullOrWhiteSpace(stripe.SecretKey))
                    {
                        return Results.BadRequest(new { error = "Stripe is not configured." });
                    }

                    Stripe.StripeConfiguration.ApiKey = stripe.SecretKey;

                    // Redirecty płatności są linkami bezpieczeństwa: produkcja ufa wyłącznie
                    // skonfigurowanym domenom (App:PublicBaseUrl / App:AllowedPublicHosts / WEBSITE_HOSTNAME).
                    if (!ClientAppUrlResolver.TryResolveSecurityBaseUrl(
                            configuration,
                            environment,
                            httpContext,
                            out var clientBaseUrl))
                    {
                        loggerFactory.CreateLogger("Checkout")
                            .LogError(
                                "Nie utworzono checkoutu: ustaw poprawny HTTPS App:PublicBaseUrl, ClientApp:PublicBaseUrl lub Admin:PublicBaseUrl");
                        return Results.Json(
                            new { error = "Płatności online są chwilowo niedostępne z powodu konfiguracji adresu aplikacji." },
                            statusCode: StatusCodes.Status503ServiceUnavailable);
                    }
                    
                    var successUrl = stripe.SuccessUrl ?? configuration["Stripe:SuccessUrl"] ?? $"{clientBaseUrl}/checkout/success";
                    var cancelUrl = stripe.CancelUrl ?? configuration["Stripe:CancelUrl"] ?? $"{clientBaseUrl}/checkout/cancel";

                    // Ten sam zestaw holdów może mieć dokładnie jedną płatność. Klucz jest
                    // stabilny także przy równoległym dwukliku/retry po utracie odpowiedzi.
                    var idempotencyKey = Payments.CheckoutIdempotencyKey.Create(customerId.Value, holdIds);
                    var depositAmount = computation.DepositAmount;
                    if (depositAmount <= 0m)
                        return Results.BadRequest(new { error = "Kwota depozytu musi być większa od zera." });
                    var depositUnitAmount = Math.Max(1, (long)Math.Round(depositAmount * 100, MidpointRounding.AwayFromZero));

                    var checkoutPayload = new Payments.CheckoutRentalPayload
                    {
                        SchemaVersion = 3,
                        Customer = new Payments.CheckoutCustomerSnapshot
                        {
                            CustomerId = customer.Id,
                            FullName = customer.FullName,
                            Email = customer.Email,
                            PhoneNumber = customer.PhoneNumber,
                            Address = customer.Address,
                            DocumentNumber = customer.DocumentNumber,
                            CompanyName = customer.CompanyName,
                            Nip = customer.Nip
                        },
                        // Pola globalne są zachowane dla odczytu starszych payloadów;
                        // docelowym źródłem są terminy wewnątrz każdej grupy tenant-a.
                        StartDateUtc = rentalGroups[0].StartDateUtc,
                        EndDateUtc = rentalGroups[0].EndDateUtc,
                        Tenants = computation.Tenants
                            .Select((group, index) =>
                            {
                                var terms = rentalTerms[group.TenantId];
                                return new Payments.CheckoutTenantPayload
                                {
                                    Sequence = index + 1,
                                    TenantId = group.TenantId,
                                    TenantName = checkoutTenantNames.GetValueOrDefault(group.TenantId) ?? "Wypożyczalnia",
                                    StartDateUtc = group.StartDateUtc,
                                    EndDateUtc = group.EndDateUtc,
                                    RentalType = group.RentalType,
                                    HoursRented = group.HoursRented,
                                    Items = group.Items.Select(item => new Payments.CheckoutRentalItemPayload
                                    {
                                        ProductId = item.ProductId,
                                        Quantity = item.Quantity,
                                        PricePerDay = item.PricePerDay,
                                        PricePerHour = item.PricePerHour,
                                        Subtotal = item.Subtotal
                                    }).ToList(),
                                    TotalAmount = group.TotalAmount,
                                    DepositAmount = group.DepositAmount,
                                    DiscountCode = group.AppliedDiscountCode,
                                    DiscountAmount = group.DiscountAmount,
                                    VoucherCode = group.AppliedVoucherCode,
                                    VoucherAmount = group.VoucherAmount,
                                    RegulationsTextSnapshot = terms.Content,
                                    RegulationsHash = terms.ContentHash,
                                    RegulationsVersion = terms.Version,
                                    RegulationsSource = terms.UsesPlatformDefault ? "PlatformDefault" : "TenantCustom"
                                };
                            })
                            .ToList(),
                        Notes = string.IsNullOrWhiteSpace(request.Notes) ? null : request.Notes.Trim(),
                        IdempotencyKey = idempotencyKey,
                        TotalAmount = computation.TotalAmount,
                        DepositAmount = depositAmount,
                        RentalType = rentalGroups[0].RentalType,
                        HoursRented = rentalGroups[0].RentalType == SharedModels.RentalTypeDto.Hourly
                            ? rentalGroups[0].HoursRented
                            : null,
                        HoldIds = holdIds,
                        AcceptedTermsVersion = LegalDocumentVersions.Terms,
                        AcknowledgedPrivacyVersion = LegalDocumentVersions.Privacy
                    };

                    if (checkoutPayload.Tenants.Count == 0)
                    {
                        return Results.BadRequest(new { error = "Brak pozycji do finalizacji." });
                    }

                    var tenantIds = checkoutPayload.Tenants.Select(t => t.TenantId).Distinct().ToList();
                    
                    // Zapisz payload w bazie danych zamiast w metadata Stripe (limit 500 znaków)
                    var payloadJson = System.Text.Json.JsonSerializer.Serialize(checkoutPayload);
                    var checkoutSession = await db.CheckoutSessions
                        .FirstOrDefaultAsync(cs => cs.IdempotencyKey == idempotencyKey, ct);
                    if (checkoutSession is not null)
                    {
                        if (checkoutSession.IsProcessed)
                            return Results.Conflict(new { error = "Ta płatność została już rozliczona." });
                        if (!string.Equals(checkoutSession.PayloadJson, payloadJson, StringComparison.Ordinal))
                        {
                            if (string.IsNullOrWhiteSpace(checkoutSession.StripeSessionId))
                            {
                                checkoutSession.PayloadJson = payloadJson;
                                await db.SaveChangesAsync(ct);
                            }
                            else
                            {
                                return Results.Conflict(new { error = "Dane koszyka zmieniły się. Odśwież rezerwację produktów." });
                            }
                        }
                    }
                    else
                    {
                        checkoutSession = new Infrastructure.Domain.CheckoutSession
                        {
                            Id = Guid.NewGuid(),
                            IdempotencyKey = idempotencyKey,
                            PayloadJson = payloadJson,
                            CreatedAtUtc = DateTime.UtcNow,
                            AcceptedTermsVersion = LegalDocumentVersions.Terms,
                            AcknowledgedPrivacyVersion = LegalDocumentVersions.Privacy,
                            LegalAcceptedAtUtc = DateTime.UtcNow,
                            ExpiresAtUtc = DateTime.UtcNow.AddMinutes(40)
                        };
                        db.CheckoutSessions.Add(checkoutSession);
                        try
                        {
                            await db.SaveChangesAsync(ct);
                        }
                        catch (DbUpdateException)
                        {
                            // Unikalny IdempotencyKey rozstrzyga równoległe żądania przed
                            // kontaktem ze Stripe. Klient może bezpiecznie ponowić próbę.
                            return Results.Conflict(new { error = "Płatność dla tego koszyka jest już inicjowana. Spróbuj ponownie za chwilę." });
                        }
                    }

                    var metadata = new Dictionary<string, string>
                    {
                        ["tenant_ids"] = string.Join(",", tenantIds),
                        ["customer_id"] = customer.Id.ToString(),
                        ["rental_start"] = rentalGroups.Min(group => group.StartDateUtc).ToString("O"),
                        ["rental_end"] = rentalGroups.Max(group => group.EndDateUtc).ToString("O"),
                        ["items_count"] = checkoutItems.Count.ToString(),
                        ["rentals_count"] = rentalGroups.Count.ToString(),
                        ["idempotency_key"] = idempotencyKey,
                        ["checkout_session_id"] = checkoutSession.Id.ToString()
                    };

                    var customerEmail = customer.Email;
                    if (string.IsNullOrWhiteSpace(customerEmail))
                        return Results.BadRequest(new { error = "Konto klienta nie ma adresu e-mail." });

                    var sessionService = new Stripe.Checkout.SessionService();
                    if (!string.IsNullOrWhiteSpace(checkoutSession.StripeSessionId))
                    {
                        var existingStripeSession = await sessionService.GetAsync(
                            checkoutSession.StripeSessionId,
                            cancellationToken: ct);
                        if (string.Equals(existingStripeSession.Status, "open", StringComparison.OrdinalIgnoreCase) &&
                            !string.IsNullOrWhiteSpace(existingStripeSession.Url))
                        {
                            return Results.Ok(new SharedModels.CheckoutSessionResponse(
                                existingStripeSession.Id,
                                existingStripeSession.Url,
                                existingStripeSession.ExpiresAt,
                                checkoutSession.ExpiresAtUtc));
                        }

                        return Results.Conflict(new
                        {
                            error = string.Equals(existingStripeSession.PaymentStatus, "paid", StringComparison.OrdinalIgnoreCase)
                                ? "Płatność została przyjęta i jest rozliczana."
                                : "Poprzednia sesja płatności wygasła. Odśwież koszyk."
                        });
                    }

                    var stripeLineItems = checkoutPayload.Tenants
                        .Select(tenant => new Stripe.Checkout.SessionLineItemOptions
                        {
                            PriceData = new Stripe.Checkout.SessionLineItemPriceDataOptions
                            {
                                Currency = "pln",
                                UnitAmount = Math.Max(
                                    1,
                                    (long)Math.Round(
                                        tenant.DepositAmount * 100m,
                                        MidpointRounding.AwayFromZero)),
                                ProductData = new Stripe.Checkout.SessionLineItemPriceDataProductDataOptions
                                {
                                    Name = $"Zwrotny depozyt — {tenant.TenantName}",
                                    Description = tenant.RentalType == SharedModels.RentalTypeDto.Hourly
                                        ? $"Rezerwacja godzinowa: {SportRental.Admin.Services.Time.PolishTimeZone.FromUtc(tenant.StartDateUtc):dd.MM.yyyy HH:mm}–{SportRental.Admin.Services.Time.PolishTimeZone.FromUtc(tenant.EndDateUtc):dd.MM.yyyy HH:mm}"
                                        : $"Rezerwacja: {SportRental.Admin.Services.Time.PolishTimeZone.FromUtc(tenant.StartDateUtc):dd.MM.yyyy}–{SportRental.Admin.Services.Time.PolishTimeZone.FromUtc(tenant.EndDateUtc):dd.MM.yyyy}"
                                }
                            },
                            Quantity = 1
                        })
                        .ToList();

                    if (stripeLineItems.Sum(item => item.PriceData?.UnitAmount ?? 0) != depositUnitAmount)
                    {
                        return Results.BadRequest(new
                        {
                            error = "Nie udało się uzgodnić kwoty depozytu dla wypożyczalni. Odśwież wycenę."
                        });
                    }

                    var connectRoutings = tenantIds
                        .Where(id => checkoutTenants.ContainsKey(id))
                        .Select(id =>
                        {
                            var t = checkoutTenants[id];
                            return new Payments.TenantStripeConnectRouting(
                                t.Id,
                                t.IsDemo,
                                t.StripeConnectedAccountId,
                                t.PlatformFeePercent);
                        })
                        .ToList();

                    var sessionOptions = Payments.StripeCheckoutOptionsBuilder.BuildSessionCreateOptions(
                        successUrl: successUrl,
                        cancelUrl: cancelUrl,
                        customerEmail: customerEmail,
                        currency: stripe.Currency,
                        enablePolishPaymentMethods: stripe.EnablePolishPaymentMethods,
                        lineItems: stripeLineItems,
                        metadata: metadata,
                        totalMinorUnits: depositUnitAmount,
                        tenantRoutings: connectRoutings,
                        expiresAtUtc: DateTime.UtcNow.AddMinutes(35));

                    Stripe.Checkout.Session session;
                    try
                    {
                        session = await sessionService.CreateAsync(
                            sessionOptions,
                            new Stripe.RequestOptions { IdempotencyKey = idempotencyKey },
                            ct);
                    }
                    catch (Stripe.StripeException ex) when (
                        Payments.StripeCheckoutOptionsBuilder.ShouldRetryCheckoutWithCardOnly(
                            ex,
                            sessionOptions.PaymentMethodTypes))
                    {
                        loggerFactory.CreateLogger("Checkout").LogWarning(
                            ex,
                            "Stripe odrzucił rozszerzone metody płatności (BLIK/P24) — ponawiam utworzenie sesji z samą kartą (card).");
                        sessionOptions.PaymentMethodTypes = ["card"];
                        session = await sessionService.CreateAsync(
                            sessionOptions,
                            new Stripe.RequestOptions { IdempotencyKey = $"{idempotencyKey}:card" },
                            ct);
                    }

                    if (string.IsNullOrWhiteSpace(session.Url))
                        return Results.BadRequest(new { error = "Stripe nie zwrócił adresu płatności." });

                    checkoutSession.StripeSessionId = session.Id;
                    checkoutSession.ExpiresAtUtc = session.ExpiresAt.AddMinutes(5);
                    foreach (var hold in holds)
                        hold.ExpiresAtUtc = checkoutSession.ExpiresAtUtc;
                    await db.SaveChangesAsync(ct);

                    return Results.Ok(new SharedModels.CheckoutSessionResponse(
                        session.Id,
                        session.Url,
                        session.ExpiresAt,
                        checkoutSession.ExpiresAtUtc));
                }
                catch (InvalidOperationException ex)
                {
                    loggerFactory.CreateLogger("Checkout")
                        .LogWarning(ex, "Odrzucono utworzenie sesji checkout");
                    return Results.BadRequest(new { error = ex.Message });
                }
                catch (Stripe.StripeException ex)
                {
                    loggerFactory.CreateLogger("Checkout")
                        .LogError(ex, "Stripe nie utworzył sesji checkout");
                    return Results.Json(
                        new { error = "Operator płatności jest chwilowo niedostępny. Spróbuj ponownie." },
                        statusCode: StatusCodes.Status502BadGateway);
                }
                catch (Exception ex)
                {
                    loggerFactory.CreateLogger("Checkout")
                        .LogError(ex, "Nieoczekiwany błąd tworzenia sesji checkout");
                    return Results.Json(
                        new { error = "Nie udało się rozpocząć płatności. Spróbuj ponownie." },
                        statusCode: StatusCodes.Status500InternalServerError);
                }
            });

            // POST /api/checkout/finalize-session/{sessionId}
            // FALLBACK ścieżka — gdy klient wraca z Stripe redirectu. Logika identyczna jak
            // w webhook handlerze (`/api/payments/webhook`). Pierwsza ścieżka która zdąży
            // (zazwyczaj webhook bo Stripe wysyła go natychmiast) tworzy rental; druga widzi
            // existing przez idempotency key i wraca success bez duplikacji.
            checkout.MapPost("/finalize-session/{sessionId}", [AllowAnonymous] async (
                string sessionId,
                Payments.CheckoutFinalizationService finalizer,
                CancellationToken ct) =>
            {
                var result = await finalizer.FinalizeAsync(sessionId, ct);
                return result.Success
                    ? Results.Ok(result)
                    : Results.Json(result, statusCode: StatusCodes.Status409Conflict);
            });

            // POST /api/payments/webhook — primary source of truth. Stripe wysyła event po
            // pomyślnej płatności (checkout.session.completed / checkout.session.async_payment_succeeded).
            // Weryfikujemy podpis HMAC-SHA256 przez Stripe.EventUtility.ValidateSignature, a sam payload
            // parsujemy przez System.Text.Json (bez rzucania wyjątku na nowszych api_version konta Stripe,
            // np. "2025-09-30.clover", oraz bez awarii Newtonsoft EventConverter na nieznanych polach).
            api.MapPost("/payments/webhook", [AllowAnonymous] async (
                HttpRequest request,
                Payments.CheckoutFinalizationService finalizer,
                Microsoft.Extensions.Options.IOptions<Payments.StripeOptions> stripeOptions,
                ILoggerFactory loggerFactory,
                CancellationToken ct) =>
            {
                var stripe = stripeOptions.Value;
                var logger = loggerFactory.CreateLogger("StripeWebhook");
                if (string.IsNullOrWhiteSpace(stripe.WebhookSecret))
                {
                    logger.LogWarning("Stripe webhook hit ale WebhookSecret nieskonfigurowany");
                    return Results.BadRequest(new { error = "Stripe webhook not configured" });
                }

                using var reader = new StreamReader(request.Body);
                var json = await reader.ReadToEndAsync(ct);
                var sigHeader = request.Headers["Stripe-Signature"].ToString();
                if (string.IsNullOrWhiteSpace(sigHeader))
                {
                    logger.LogWarning("Stripe webhook bez nagłówka Stripe-Signature");
                    return Results.BadRequest(new { error = "Signature verification failed" });
                }

                try
                {
                    Stripe.EventUtility.ValidateSignature(json, sigHeader, stripe.WebhookSecret);
                }
                catch (Stripe.StripeException ex)
                {
                    logger.LogWarning(ex, "Stripe webhook signature verification failed");
                    return Results.BadRequest(new { error = "Signature verification failed" });
                }

                string? eventType;
                string? sessionId = null;
                string? paymentStatus = null;
                try
                {
                    using var doc = System.Text.Json.JsonDocument.Parse(json);
                    var root = doc.RootElement;
                    eventType = root.TryGetProperty("type", out var typeProp) &&
                                typeProp.ValueKind == System.Text.Json.JsonValueKind.String
                        ? typeProp.GetString()
                        : null;

                    if (root.TryGetProperty("data", out var dataProp) &&
                        dataProp.ValueKind == System.Text.Json.JsonValueKind.Object &&
                        dataProp.TryGetProperty("object", out var objProp) &&
                        objProp.ValueKind == System.Text.Json.JsonValueKind.Object)
                    {
                        if (objProp.TryGetProperty("id", out var idProp) &&
                            idProp.ValueKind == System.Text.Json.JsonValueKind.String)
                        {
                            sessionId = idProp.GetString();
                        }

                        if (objProp.TryGetProperty("payment_status", out var psProp) &&
                            psProp.ValueKind == System.Text.Json.JsonValueKind.String)
                        {
                            paymentStatus = psProp.GetString();
                        }
                    }
                }
                catch (System.Text.Json.JsonException ex)
                {
                    logger.LogWarning(ex, "Stripe webhook zawiera nieprawidłowy JSON");
                    return Results.BadRequest(new { error = "Invalid webhook payload" });
                }

                if (string.Equals(eventType, "checkout.session.completed", StringComparison.Ordinal) ||
                    string.Equals(eventType, "checkout.session.async_payment_succeeded", StringComparison.Ordinal))
                {
                    if (string.IsNullOrWhiteSpace(sessionId))
                    {
                        logger.LogWarning("Stripe webhook {Type} bez identyfikatora sesji", eventType);
                        return Results.BadRequest(new { error = "Missing session id" });
                    }

                    // Dla metod asynchronicznych (np. Przelewy24) checkout.session.completed może przyjść
                    // ze statusem payment_status="unpaid" przed rozliczeniem banku — finalizację wykona wtedy
                    // kolejne zdarzenie checkout.session.async_payment_succeeded.
                    if (string.Equals(eventType, "checkout.session.completed", StringComparison.Ordinal) &&
                        string.Equals(paymentStatus, "unpaid", StringComparison.OrdinalIgnoreCase))
                    {
                        logger.LogInformation(
                            "Stripe webhook: checkout.session.completed {SessionId} oczekuje na rozliczenie asynchroniczne (payment_status=unpaid)",
                            sessionId);
                        return Results.Ok();
                    }

                    logger.LogInformation("Stripe webhook: {EventType} {SessionId}", eventType, sessionId);
                    var result = await finalizer.FinalizeAsync(sessionId, ct);
                    if (!result.Success && !result.Refunded)
                    {
                        logger.LogWarning("Webhook finalize NIE udało się dla {SessionId}: {Reason}", sessionId, result.Message);
                        return Results.StatusCode(StatusCodes.Status500InternalServerError);
                    }
                    if (result.Refunded)
                    {
                        logger.LogWarning(
                            "Webhook finalize zakończył się automatycznym zwrotem dla {SessionId}: {Reason}",
                            sessionId,
                            result.Message);
                    }
                }
                else if (string.Equals(eventType, "checkout.session.async_payment_failed", StringComparison.Ordinal))
                {
                    logger.LogWarning(
                        "Stripe webhook: asynchroniczna płatność nie powiodła się dla sesji {SessionId}",
                        sessionId ?? "(brak)");
                }
                else
                {
                    logger.LogDebug("Stripe webhook: ignoruję event type {Type}", eventType ?? "(null)");
                }

                return Results.Ok();
            });

        }
        
        private static string SanitizeSmsLog(string? value)
        {
            if (string.IsNullOrEmpty(value))
                return string.Empty;

            var trimmed = value.Length > 160 ? value[..160] : value;
            return trimmed.Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' ');
        }

#pragma warning disable CS0618 // The whole method is the intentionally retained legacy flow.
        [Obsolete("Legacy SMS reply confirmation endpoints. Use /confirm/{token} link confirmation instead.")]
        private static void MapLegacySmsConfirmationEndpoints(IEndpointRouteBuilder api)
        {
            var sms = api.MapGroup("/sms");
            
            sms.MapGet("/incoming", [AllowAnonymous] async (
                ISmsConfirmationService confirmationService,
                ILoggerFactory loggerFactory,
                string? wiadomosc,
                string? numer,
                string? data,
                string? id,
                CancellationToken ct) =>
            {
                var logger = loggerFactory.CreateLogger("SmsWebhook");
                logger.LogInformation("Incoming SMS webhook: numer={Numer}, wiadomosc={Wiadomosc}, data={Data}, id={Id}", 
                    SanitizeSmsLog(numer), SanitizeSmsLog(wiadomosc), SanitizeSmsLog(data), SanitizeSmsLog(id));
                
                if (string.IsNullOrWhiteSpace(numer) || string.IsNullOrWhiteSpace(wiadomosc))
                {
                    return Results.Text("OK");
                }
                
                try
                {
                    var result = await confirmationService.ProcessIncomingSmsAsync(numer, wiadomosc, id, ct);
                    logger.LogInformation("SMS processed: IsProcessed={IsProcessed}, IsConfirmation={IsConfirmation}, RentalId={RentalId}", 
                        result.IsProcessed, result.IsConfirmation, result.RentalId);
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Error processing incoming SMS from {Numer}", SanitizeSmsLog(numer));
                }
                
                return Results.Text("OK");
            }).RequireRateLimiting("api");
            
            sms.MapPost("/incoming", [AllowAnonymous] async (
                ISmsConfirmationService confirmationService,
                ILoggerFactory loggerFactory,
                HttpRequest request,
                CancellationToken ct) =>
            {
                var logger = loggerFactory.CreateLogger("SmsWebhook");
                var form = await request.ReadFormAsync(ct);
                
                var numer = form["sms_from"].FirstOrDefault() 
                    ?? form["phone"].FirstOrDefault() 
                    ?? form["numer"].FirstOrDefault();
                var wiadomosc = form["sms_text"].FirstOrDefault() 
                    ?? form["text"].FirstOrDefault() 
                    ?? form["wiadomosc"].FirstOrDefault() 
                    ?? form["message"].FirstOrDefault();
                var id = form["id"].FirstOrDefault() ?? form["message_id"].FirstOrDefault();
                var smsTo = form["sms_to"].FirstOrDefault();
                var smsDate = form["sms_date"].FirstOrDefault();
                var username = form["username"].FirstOrDefault();
                
                logger.LogInformation(
                    "Incoming SMS POST webhook: from={Numer}, text={Wiadomosc}, id={Id}, to={SmsTo}, date={SmsDate}, user={Username}", 
                    SanitizeSmsLog(numer), SanitizeSmsLog(wiadomosc), SanitizeSmsLog(id),
                    SanitizeSmsLog(smsTo), SanitizeSmsLog(smsDate), SanitizeSmsLog(username));
                
                if (string.IsNullOrWhiteSpace(numer) || string.IsNullOrWhiteSpace(wiadomosc))
                {
                    return Results.Text("OK");
                }
                
                try
                {
                    var result = await confirmationService.ProcessIncomingSmsAsync(numer, wiadomosc, id, ct);
                    logger.LogInformation("SMS processed: IsProcessed={IsProcessed}, IsConfirmation={IsConfirmation}, RentalId={RentalId}", 
                        result.IsProcessed, result.IsConfirmation, result.RentalId);
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Error processing incoming SMS from {Numer}", SanitizeSmsLog(numer));
                }
                
                return Results.Text("OK");
            }).RequireRateLimiting("api");
            
            // Endpoint do wysyłania SMS z prośbą o potwierdzenie umowy (dla panelu admina)
            sms.MapPost("/send-confirmation/{rentalId:guid}", [Authorize] async (
                Guid rentalId,
                IDbContextFactory<ApplicationDbContext> dbFactory,
                ITenantProvider tenantProvider,
                ISmsConfirmationService confirmationService,
                ISmsSender smsSender,
                ILoggerFactory loggerFactory,
                CancellationToken ct) =>
            {
                var logger = loggerFactory.CreateLogger("SmsWebhook");
                var tenantId = tenantProvider.GetCurrentTenantId();
                if (tenantId == null || tenantId == Guid.Empty)
                    return Results.Unauthorized();
                
                await using var db = await dbFactory.CreateDbContextAsync(ct);
                db.RequireTenant(tenantId.Value);
                
                var rental = await db.Rentals
                    .Include(r => r.Customer)
                    .FirstOrDefaultAsync(r => r.Id == rentalId, ct);
                
                if (rental == null)
                    return Results.NotFound(new { error = "Wynajem nie znaleziony" });
                
                if (rental.Customer == null || string.IsNullOrWhiteSpace(rental.Customer.PhoneNumber))
                    return Results.BadRequest(new { error = "Klient nie ma numeru telefonu" });
                
                if (rental.IsSmsConfirmed)
                    return Results.BadRequest(new { error = "Umowa już została potwierdzona przez SMS" });
                
                try
                {
                    // Wygeneruj kod potwierdzenia (zapisuje do bazy)
                    await confirmationService.GenerateConfirmationCodeAsync(rentalId, ct);
                    
                    // Wyślij SMS z prośbą o potwierdzenie (z emailem klienta)
                    await smsSender.SendContractConfirmationRequestAsync(
                        rental.Customer.PhoneNumber, 
                        rental.Customer.FullName ?? "Kliencie", 
                        rentalId,
                        rental.Customer.Email,
                        ct);
                    
                    logger.LogInformation("Sent contract confirmation SMS for rental {RentalId} to {Phone}", 
                        rentalId, rental.Customer.PhoneNumber);
                    
                    return Results.Ok(new { 
                        success = true, 
                        message = $"SMS z prośbą o potwierdzenie wysłany do {rental.Customer.PhoneNumber}" 
                    });
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Failed to send confirmation SMS for rental {RentalId}", rentalId);
                    return Results.BadRequest(new { error = $"Błąd wysyłania SMS: {ex.Message}" });
                }
            });
        }
#pragma warning restore CS0618
    }
}
