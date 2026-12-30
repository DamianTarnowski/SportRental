using System.Security.Claims;
using Blazored.LocalStorage;
using Bunit;
using AwesomeAssertions;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using MudBlazor;
using MudBlazor.Services;
using SportRental.Client.Pages;
using SportRental.Client.Services;
using SportRental.Shared.Localization;
using SportRental.Shared.Models;
using SportRental.Shared.Services;
using SportRental.Shared.Time;
using CartModel = SportRental.Shared.Models.Cart;

namespace SportRental.Client.Tests.Pages;

public sealed class B2bCheckoutAndCatalogPolishTests : AsyncBunitContext
{
    [Fact]
    public void Checkout_B2bInvoiceToggle_BlocksInvalidNip_AndSubmitsNormalizedCompanyAndNipOnValidInput()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddMudServices();
        Services.AddPolishMudLocalization();

        var api = new Mock<IApiService>();
        var cartSvc = new Mock<ICartService>();
        var customerSession = new Mock<ICustomerSessionService>();

        var productId = Guid.NewGuid();
        var tenantId = Guid.NewGuid();
        var cart = new CartModel
        {
            Items =
            [
                new CartItem
                {
                    ProductId = productId,
                    ProductName = "Narty Atomic Q9",
                    TenantId = tenantId,
                    TenantName = "Tatry Ski",
                    DailyPrice = 150m,
                    Quantity = 1,
                    StartDate = PolishRentalTime.NowLocal.AddDays(1),
                    EndDate = PolishRentalTime.NowLocal.AddDays(2)
                }
            ]
        };
        cartSvc.Setup(s => s.GetCart()).Returns(cart);
        cartSvc.Setup(s => s.RefreshHoldsIfNeededAsync(It.IsAny<TimeSpan?>())).Returns(Task.CompletedTask);
        cartSvc.Setup(s => s.EnsureHoldsAsync()).ReturnsAsync(true);

        api.Setup(s => s.GetPaymentQuoteAsync(It.IsAny<PaymentQuoteRequest>()))
            .ReturnsAsync(new PaymentQuoteResponse
            {
                TotalAmount = 150m,
                DepositAmount = 40m,
                RentalCount = 1,
                Items = [new PaymentQuoteItemBreakdown { ProductId = productId, Subtotal = 150m }],
                Tenants =
                [
                    new TenantQuoteBreakdown
                    {
                        TenantId = tenantId,
                        TenantName = "Tatry Ski",
                        StartDateUtc = DateTime.UtcNow.AddDays(1),
                        EndDateUtc = DateTime.UtcNow.AddDays(2),
                        TotalAmount = 150m,
                        DepositAmount = 40m,
                        RentalTerms = new RentalTermsSummary
                        {
                            Title = "Regulamin Tatry Ski",
                            Version = "v1",
                            ContentHash = "hash-1",
                            Content = "Warunki najmu"
                        }
                    }
                ]
            });

        GuestSessionPayload? capturedGuestPayload = null;
        api.Setup(s => s.CreateGuestSessionAsync(It.IsAny<GuestSessionPayload>()))
            .Callback<GuestSessionPayload>(payload => capturedGuestPayload = payload)
            .ReturnsAsync(new GuestSessionResult
            {
                CustomerId = Guid.NewGuid(),
                Email = "biuro@sportteam.pl",
                FullName = "Marek Nowak",
                ExpiresIn = 1800
            });

        api.Setup(s => s.CreateCheckoutSessionAsync(It.IsAny<CreateCheckoutSessionRequest>()))
            .ReturnsAsync((CheckoutStartResult)new CheckoutSessionResponse("cs_test_123", "", DateTime.UtcNow.AddMinutes(30)));

        Services.AddSingleton(api.Object);
        Services.AddSingleton(cartSvc.Object);
        Services.AddSingleton(customerSession.Object);
        Services.AddSingleton<AuthenticationStateProvider>(new TestAuthStateProvider(new ClaimsPrincipal(new ClaimsIdentity())));

        Render<MudPopoverProvider>();
        var cut = Render<Checkout>();

        cut.WaitForElement(".checkout-submit-btn");
        cut.Find("#checkout-fullname").Change("Marek Nowak");
        cut.Find("#checkout-email").Change("biuro@sportteam.pl");
        cut.FindComponents<MudTextField<string>>().First().Find("input").Input("600700800");
        cut.Find(".checkout-tenant-legal-ack input").Change(true);
        cut.Find(".checkout-legal-ack input").Change(true);

        // Włącz fakturę VAT na firmę z błędnym NIP -> walidacja musi zablokować wysyłkę
        cut.Find("[data-testid='checkout-b2b-toggle']").Change(true);
        cut.WaitForElement("[data-testid='checkout-company-name']");
        cut.Find("[data-testid='checkout-company-nip']").Change("1234567890");

        cut.WaitForAssertion(() => cut.Find(".checkout-submit-btn").HasAttribute("disabled").Should().BeFalse());
        cut.Find(".checkout-submit-btn").Click();

        cut.WaitForAssertion(() =>
        {
            cut.Markup.Should().Contain("Podaj nazwę firmy do faktury VAT.");
            cut.Markup.Should().Contain("Podaj poprawny 10-cyfrowy numer NIP firmy");
        });
        capturedGuestPayload.Should().BeNull();

        // Uzupełnij poprawne dane B2B z prefiksem PL i myślnikami -> normalizacja do 10 cyfr
        cut.Find("[data-testid='checkout-company-name']").Change("  Sport Team Sp. z o.o.  ");
        cut.Find("[data-testid='checkout-company-nip']").Change("PL 526-104-08-28");
        cut.Find(".checkout-submit-btn").Click();

        cut.WaitForAssertion(() => capturedGuestPayload.Should().NotBeNull());
        capturedGuestPayload!.CompanyName.Should().Be("Sport Team Sp. z o.o.");
        capturedGuestPayload.Nip.Should().Be("5261040828");
    }

    [Fact]
    public void Profile_SavesNormalizedB2bCompanyAndNip_AndBlocksInvalidNip()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddMudServices();
        Services.AddPolishMudLocalization();

        var customerId = Guid.NewGuid();
        var api = new Mock<IApiService>();
        var session = new Mock<ICustomerSessionService>();
        var config = new ConfigurationBuilder().Build();
        var identity = new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, Guid.NewGuid().ToString("D")),
            new Claim(ClaimTypes.Email, "firma@klient.pl"),
            new Claim("customer-id", customerId.ToString("D"))
        ], "TestAuth");
        var authProvider = new TestAuthStateProvider(new ClaimsPrincipal(identity));

        api.Setup(s => s.GetCustomerAsync(customerId))
            .ReturnsAsync(new CustomerDto
            {
                Id = customerId,
                FullName = "Katarzyna Wiśniewska",
                Email = "firma@klient.pl",
                PhoneNumber = "+48 501 202 303"
            });

        CreateCustomerRequest? capturedUpdate = null;
        api.Setup(s => s.UpdateCustomerAsync(customerId, It.IsAny<CreateCustomerRequest>()))
            .Callback<Guid, CreateCustomerRequest>((_, req) => capturedUpdate = req)
            .ReturnsAsync((Guid id, CreateCustomerRequest req) => new CustomerDto
            {
                Id = id,
                FullName = req.FullName,
                Email = req.Email,
                PhoneNumber = req.PhoneNumber,
                CompanyName = req.CompanyName,
                Nip = req.Nip
            });

        Services.AddSingleton(api.Object);
        Services.AddSingleton(session.Object);
        Services.AddSingleton<IConfiguration>(config);
        Services.AddSingleton<AuthenticationStateProvider>(authProvider);
        Services.AddSingleton(new AuthService(
            new HttpClient { BaseAddress = new Uri("http://localhost/") },
            authProvider,
            session.Object,
            config));

        Render<MudPopoverProvider>();
        var cut = Render<Profile>();
        cut.WaitForElement("#companyNip");

        // Niepoprawny NIP blokuje zapis formularza
        cut.Find("#companyName").Change("Górska Akademia Sp. z o.o.");
        cut.Find("#companyNip").Change("526-104-08-29");
        cut.Find("form").Submit();

        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Podaj poprawny 10-cyfrowy numer NIP firmy"));
        capturedUpdate.Should().BeNull();

        // Poprawny NIP z prefiksem PL i spacjami zapisuje znormalizowany ciąg 10 cyfr
        cut.Find("#companyNip").Change("PL 526 104 08 28");
        cut.Find("form").Submit();

        cut.WaitForAssertion(() =>
        {
            capturedUpdate.Should().NotBeNull();
            cut.Markup.Should().Contain("Dane zostały zapisane pomyślnie!");
        });
        capturedUpdate!.CompanyName.Should().Be("Górska Akademia Sp. z o.o.");
        capturedUpdate.Nip.Should().Be("5261040828");
    }

    [Fact]
    public void Products_CollapsesDesktopCategoryChipsAboveTen_AndExpandsOnToggle()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddMudServices();
        Services.AddPolishMudLocalization();

        var api = new Mock<IApiService>();
        var cartSvc = new Mock<ICartService>();
        var localStorage = new Mock<ILocalStorageService>();
        var categories = Enumerable.Range(1, 15)
            .Select(i => $"Kategoria-{i:D2}")
            .ToList();

        api.Setup(s => s.GetProductCatalogFacetsAsync())
            .ReturnsAsync(new ProductCatalogFacetsDto
            {
                Categories = categories,
                Locations = [new ProductCatalogLocationFacetDto { City = "Zakopane", Voivodeship = "małopolskie" }],
                Tenants = []
            });
        api.Setup(s => s.GetProductsPagedAsync(It.IsAny<ProductFilterRequest>()))
            .ReturnsAsync(new ProductsPagedResponse { Page = 1, PageSize = 12, TotalPages = 1 });
        cartSvc.Setup(s => s.GetCart()).Returns(new CartModel());

        Services.AddSingleton(api.Object);
        Services.AddSingleton(cartSvc.Object);
        Services.AddSingleton(TimeProvider.System);
        Services.AddSingleton(new TenantService(
            new HttpClient(new EmptyJsonArrayHandler()) { BaseAddress = new Uri("http://localhost/") },
            localStorage.Object));

        SetRendererInfo(new Microsoft.AspNetCore.Components.RendererInfo("Server", true));
        var cut = Render<Products>();

        cut.WaitForAssertion(() =>
        {
            var chips = cut.FindAll(".filter-chips .filter-chip");
            // 1 ("Wszystkie") + 10 widocznych kategorii + 1 ("+ Pokaż więcej (5)") = 12
            chips.Should().HaveCount(12);
            cut.Find(".filter-chip-more").TextContent.Should().Contain("+ Pokaż więcej (5)");
        });

        cut.Find(".filter-chip-more").Click();
        cut.WaitForAssertion(() =>
        {
            var chips = cut.FindAll(".filter-chips .filter-chip");
            // 1 ("Wszystkie") + 15 kategorii + 1 ("Pokaż mniej") = 17
            chips.Should().HaveCount(17);
            cut.Find(".filter-chip-more").TextContent.Should().Contain("Pokaż mniej");
        });

        cut.Find(".filter-chip-more").Click();
        cut.WaitForAssertion(() => cut.FindAll(".filter-chips .filter-chip").Should().HaveCount(12));
    }

    private sealed class TestAuthStateProvider(ClaimsPrincipal principal) : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync() =>
            Task.FromResult(new AuthenticationState(principal));
    }

    private sealed class EmptyJsonArrayHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent("[]", System.Text.Encoding.UTF8, "application/json")
            });
    }
}
