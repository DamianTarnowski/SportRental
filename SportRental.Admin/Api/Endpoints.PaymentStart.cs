using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;
using SportRental.Admin.Payments;
using SportRental.Admin.Services;
using SportRental.Admin.Services.Auth;
using SportRental.Admin.Services.Sales;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;
using SportRental.Shared.Legal;
using SharedModels = SportRental.Shared.Models;

namespace SportRental.Admin.Api
{
    /// <summary>Wspólne otwarcie płatności Stripe dla wynajmu, wynajmu z towarem i samego towaru.</summary>
    public static partial class Endpoints
    {
        /// <summary>Dwa złote w groszach: mniejszej płatności w złotówkach Stripe nie przyjmuje.</summary>
        private const long SmallestPayment = 200;

        private sealed record PaymentReturnUrls(string Success, string Cancel);

        private sealed record PaymentStart(
            IDbContextFactory<ApplicationDbContext> Factory, StripeOptions Stripe, PaymentReturnUrls Urls, CheckoutRentalPayload Payload,
            IReadOnlyCollection<ReservationHold> Holds, Guid? AccountId, string Email, List<Stripe.Checkout.SessionLineItemOptions> Lines,
            List<TenantStripeConnectRouting> Routings, long Amount, Dictionary<string, string> Metadata, ILoggerFactory Loggers);

        // POST /api/checkout/create-goods-session: zakup samych towarów, bez wynajmu i bez rezerwacji sprzętu.
        private static void MapGoodsCheckout(IEndpointRouteBuilder checkout)
        {
            checkout.MapPost("/create-goods-session", [Authorize(AuthenticationSchemes = ApiAuthSchemes)] async (
                IDbContextFactory<ApplicationDbContext> dbFactory,
                IConfiguration configuration,
                IWebHostEnvironment environment,
                HttpContext httpContext,
                Microsoft.Extensions.Options.IOptions<StripeOptions> stripeOptions,
                ClaimsPrincipal user,
                ILoggerFactory loggerFactory,
                SharedModels.CreateGoodsCheckoutRequest request,
                Kombajn.AspNetCore.KombajnErrorReporter errorReporter,
                CancellationToken ct) =>
            {
                if (request.AcceptedTermsVersion != LegalDocumentVersions.Terms || request.AcknowledgedPrivacyVersion != LegalDocumentVersions.Privacy)
                    return Results.BadRequest(new
                    {
                        error = "Przed płatnością zaakceptuj aktualny regulamin i potwierdź zapoznanie się z polityką prywatności."
                    });
                if (user.GetCustomerId() is not { } customerId)
                    return Results.Forbid();
                if (request.PurchaseId == Guid.Empty || request.Sales is not { Count: > 0 })
                    return Results.BadRequest(new { error = "Koszyk jest pusty. Dodaj towar i spróbuj ponownie." });

                try
                {
                    await using var db = await dbFactory.CreateDbContextAsync(ct);
                    var pricing = await SaleCatalog.PriceAsync(db, request.Sales, ct);
                    if (pricing is SaleProblem problem)
                        return GoodsRefusal(problem, errorReporter);
                    if (pricing is not SalePriced goods)
                        throw new InvalidOperationException("Brak wyceny towarów.");

                    var customer = await db.Customers.IgnoreQueryFilters().AsNoTracking().FirstOrDefaultAsync(c => c.Id == customerId, ct);
                    if (customer is null)
                        return Results.BadRequest(new { error = "Nie znaleziono klienta." });
                    if (string.IsNullOrWhiteSpace(customer.Email))
                        return Results.BadRequest(new { error = "Konto klienta nie ma adresu e-mail." });

                    var selection = CheckoutBuyer.ForOrder(customer, request.Billing);
                    if (selection is not CheckoutCustomerSnapshot buyer)
                    {
                        var message = selection is SharedModels.ReservationRefused rejected ? rejected.Message : "Sprawdź dane do faktury.";
                        errorReporter.ReportRefusal("checkout.billing_invalid", message);
                        return Results.BadRequest(new { error = message, code = "checkout.billing_invalid" });
                    }

                    var stripe = stripeOptions.Value;
                    if (ReadPaymentReturnUrls(stripe, configuration, environment, httpContext, loggerFactory, out var urls) is { } unavailable)
                        return unavailable;

                    var amount = goods.Sales.Sum(sale => ToMinorUnits(sale.TotalAmount));
                    if (amount < SmallestPayment)
                        return GoodsRefusal(new("checkout.amount_too_small", "Online można zapłacić od 2 zł. Dodaj coś jeszcze albo kup na miejscu."), errorReporter);

                    var payload = new CheckoutRentalPayload
                    {
                        SchemaVersion = 3,
                        Customer = buyer,
                        Sales = goods.Sales,
                        IdempotencyKey = CheckoutIdempotencyKey.ForGoods(customerId, request.PurchaseId),
                        PurchaseId = request.PurchaseId,
                        AcceptedTermsVersion = LegalDocumentVersions.Terms,
                        AcknowledgedPrivacyVersion = LegalDocumentVersions.Privacy
                    };
                    Guid? accountId = !user.IsInRole("GuestCustomer") &&
                        Guid.TryParse(user.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : null;
                    return await OpenPaymentAsync(new(
                        dbFactory, stripe, urls, payload, [], accountId, customer.Email, GoodsLineItems(goods.Sales), goods.Routings,
                        amount, new Dictionary<string, string>
                        {
                            ["tenant_ids"] = string.Join(",", goods.Sales.Select(sale => sale.TenantId)),
                            ["customer_id"] = customer.Id.ToString(),
                            ["items_count"] = goods.Sales.Sum(sale => sale.Lines.Count).ToString()
                        }, loggerFactory), errorReporter, ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    return PaymentStartFailure(ex, loggerFactory);
                }
            });
        }

        private static IResult GoodsRefusal(SaleProblem problem, Kombajn.AspNetCore.KombajnErrorReporter errorReporter)
        {
            errorReporter.ReportRefusal(problem.Code, problem.Message);
            return Results.Conflict(new { code = problem.Code, error = problem.Message });
        }

        private static long ToMinorUnits(decimal amount) => (long)Math.Round(amount * 100m, MidpointRounding.AwayFromZero);

        /// <summary>Każdy towar jest osobną pozycją na stronie płatności, a wysyłka ostatnią pozycją swojego sklepu.</summary>
        private static List<Stripe.Checkout.SessionLineItemOptions> GoodsLineItems(IReadOnlyList<CheckoutSalePayload> sales)
        {
            var items = new List<Stripe.Checkout.SessionLineItemOptions>();
            foreach (var sale in sales)
            {
                items.AddRange(sale.Lines.Select(line => Line(line.Name, $"Sprzedaje {sale.TenantName}", line.UnitPrice, line.Quantity)));
                if (sale.ShippingAmount > 0m)
                    items.Add(Line("Wysyłka", $"Nadaje {sale.TenantName}", sale.ShippingAmount, 1));
            }
            return items;

            static Stripe.Checkout.SessionLineItemOptions Line(string name, string description, decimal price, int quantity) => new()
            {
                PriceData = new()
                {
                    Currency = "pln",
                    UnitAmount = ToMinorUnits(price),
                    ProductData = new() { Name = name, Description = description }
                },
                Quantity = quantity
            };
        }

        /// <summary>Zwraca gotową odmowę, gdy płatności nie są skonfigurowane.</summary>
        private static IResult? ReadPaymentReturnUrls(
            StripeOptions stripe, IConfiguration configuration, IWebHostEnvironment environment, HttpContext httpContext,
            ILoggerFactory loggers, out PaymentReturnUrls urls)
        {
            urls = new(string.Empty, string.Empty);
            if (string.IsNullOrWhiteSpace(stripe.SecretKey))
                return Results.BadRequest(new { error = "Wypożyczalnia nie przyjmuje jeszcze płatności online. Zadzwoń do niej, żeby dokończyć zamówienie." });

            Stripe.StripeConfiguration.ApiKey = stripe.SecretKey;

            // Redirecty płatności są linkami bezpieczeństwa: produkcja ufa wyłącznie
            // skonfigurowanym domenom (App:PublicBaseUrl / App:AllowedPublicHosts / WEBSITE_HOSTNAME).
            if (!ClientAppUrlResolver.TryResolveSecurityBaseUrl(configuration, environment, httpContext, out var root))
            {
                loggers.CreateLogger("Checkout").LogError(
                    "Nie utworzono checkoutu: ustaw poprawny HTTPS App:PublicBaseUrl, ClientApp:PublicBaseUrl lub Admin:PublicBaseUrl");
                return Results.Json(
                    new { error = "Płatności online są chwilowo niedostępne z powodu konfiguracji adresu aplikacji." },
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }

            urls = new(
                stripe.SuccessUrl ?? configuration["Stripe:SuccessUrl"] ?? $"{root}/checkout/success",
                stripe.CancelUrl ?? configuration["Stripe:CancelUrl"] ?? $"{root}/checkout/cancel");
            return null;
        }

        private static async Task<IResult> OpenPaymentAsync(
            PaymentStart start, Kombajn.AspNetCore.KombajnErrorReporter errorReporter, CancellationToken ct)
        {
            var sessions = new Stripe.Checkout.SessionService();
            foreach (var outdated in await CheckoutReservations.FindOutdatedAsync(start.Factory, start.Payload, start.Holds, ct))
            {
                // Klient wrócił ze Stripe i zmienił zamówienie. Poprzednie sesje trzeba zamknąć u operatora,
                // zanim powstanie nowa, inaczej dałoby się zapłacić dwa razy.
                var state = await CloseSessionAsync(sessions, outdated.StripeSessionId!, ct);
                var link = await CheckoutProviderState.RecordAsync(start.Factory, outdated.Id, state);
                if (state.Status != "expired")
                    return Results.Conflict(new
                    {
                        error = link is SharedModels.ReservationRefused known ? known.Message : "Trwa poprzednia płatność. Sprawdź status zamówienia."
                    });
            }

            var claim = await CheckoutReservations.ClaimAsync(start.Factory, start.Payload, start.Holds, start.AccountId, ct);
            if (claim is SharedModels.ReservationRefused refusal)
                return Results.Conflict(new { error = refusal.Message });
            if (claim is SharedModels.PurchaseSettled)
                return GoodsRefusal(new(SharedModels.PurchaseSettled.Code, SharedModels.PurchaseSettled.Message), errorReporter);
            if (claim is not CheckoutSession checkoutSession)
                throw new InvalidOperationException("Brak potwierdzenia rezerwacji.");

            // Provider I/O is outside the serializable reservation transaction.
            var idempotencyKey = checkoutSession.IdempotencyKey;
            start.Metadata["idempotency_key"] = idempotencyKey;
            start.Metadata["checkout_session_id"] = checkoutSession.Id.ToString();
            if (!string.IsNullOrWhiteSpace(checkoutSession.StripeSessionId))
            {
                var existing = await sessions.GetAsync(checkoutSession.StripeSessionId, cancellationToken: ct);
                return CheckoutLinkResult(await CheckoutProviderState.RecordAsync(start.Factory, checkoutSession.Id, existing));
            }

            var options = StripeCheckoutOptionsBuilder.BuildSessionCreateOptions(
                successUrl: start.Urls.Success,
                cancelUrl: start.Urls.Cancel,
                customerEmail: start.Email,
                currency: start.Stripe.Currency,
                enablePolishPaymentMethods: start.Stripe.EnablePolishPaymentMethods,
                lineItems: start.Lines,
                metadata: start.Metadata,
                totalMinorUnits: start.Amount,
                tenantRoutings: start.Routings,
                expiresAtUtc: checkoutSession.CreatedAtUtc.AddMinutes(35));

            // Once the short claim has committed, a closed browser must not
            // interrupt persisting the provider response. Bound both phases.
            using var providerTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            Stripe.Checkout.Session session;
            try
            {
                try
                {
                    session = await sessions.CreateAsync(options, new Stripe.RequestOptions { IdempotencyKey = idempotencyKey }, providerTimeout.Token);
                }
                catch (Stripe.StripeException ex) when (
                    StripeCheckoutOptionsBuilder.ShouldRetryCheckoutWithCardOnly(ex, options.PaymentMethodTypes))
                {
                    start.Loggers.CreateLogger("Checkout").LogWarning(
                        "Stripe odrzucił rozszerzone metody płatności. Ponawiam utworzenie sesji z samą kartą.");
                    options.PaymentMethodTypes = ["card"];
                    session = await sessions.CreateAsync(options, new Stripe.RequestOptions { IdempotencyKey = $"{idempotencyKey}:card" }, providerTimeout.Token);
                }
            }
            catch (Stripe.StripeException ex) when (
                ex.HttpStatusCode == System.Net.HttpStatusCode.BadRequest && ex.StripeError?.Type == "invalid_request_error")
            {
                await CheckoutProviderState.RejectFirstAttemptAsync(start.Factory, checkoutSession.Id);
                throw;
            }
            catch (OperationCanceledException) when (providerTimeout.IsCancellationRequested)
            {
                return Results.Json(new { error = "Trwa sprawdzanie płatności. Spróbuj ponownie za chwilę." },
                    statusCode: StatusCodes.Status504GatewayTimeout);
            }

            return CheckoutLinkResult(await CheckoutProviderState.RecordAsync(start.Factory, checkoutSession.Id, session));
        }

        private static async Task<Stripe.Checkout.Session> CloseSessionAsync(Stripe.Checkout.SessionService sessions, string id, CancellationToken ct)
        {
            try
            {
                return await sessions.ExpireAsync(id, cancellationToken: ct);
            }
            catch (Stripe.StripeException ex) when (ex.HttpStatusCode == System.Net.HttpStatusCode.BadRequest)
            {
                // Zamknąć można tylko otwartą sesję. Opłaconą albo wygasłą trzeba odczytać.
                return await sessions.GetAsync(id, cancellationToken: ct);
            }
        }

        private static IResult PaymentStartFailure(Exception exception, ILoggerFactory loggers)
        {
            var logger = loggers.CreateLogger("Checkout");
            switch (exception)
            {
                case InvalidOperationException:
                    logger.LogWarning(exception, "Odrzucono utworzenie sesji checkout");
                    return Results.BadRequest(new { error = exception.Message });
                case Stripe.StripeException:
                    logger.LogError(exception, "Stripe nie utworzył sesji checkout");
                    return Results.Json(new { error = "Operator płatności jest chwilowo niedostępny. Spróbuj ponownie." },
                        statusCode: StatusCodes.Status502BadGateway);
                default:
                    logger.LogError(exception, "Nieoczekiwany błąd tworzenia sesji checkout");
                    return Results.Json(new { error = "Nie udało się rozpocząć płatności. Spróbuj ponownie." },
                        statusCode: StatusCodes.Status500InternalServerError);
            }
        }
    }
}
