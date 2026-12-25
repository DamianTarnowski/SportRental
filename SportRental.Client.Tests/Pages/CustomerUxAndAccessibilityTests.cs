using System.Globalization;
using Blazored.LocalStorage;
using Bunit;
using FluentAssertions;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using MudBlazor.Services;
using MudBlazor.Utilities;
using SportRental.Client.Components;
using SportRental.Client.Layout;
using SportRental.Client.Pages;
using SportRental.Client.Services;
using SportRental.Shared.Models;
using SportRental.Shared.Services;

namespace SportRental.Client.Tests.Pages;

public sealed class CustomerUxAndAccessibilityTests : AsyncBunitContext
{
    [Fact]
    public void MyRentals_StatusFilterChips_FilterOrdersByActiveCompletedAndCancelled_AndResetCleanly()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddMudServices();

        var api = new Mock<IApiService>();
        var nowUtc = new DateTime(2026, 7, 15, 10, 0, 0, DateTimeKind.Utc);
        api.Setup(x => x.GetMyRentalsAsync(It.IsAny<string?>(), It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<Guid?>()))
            .ReturnsAsync(new List<MyRentalDto>
        {
            new()
            {
                Id = Guid.NewGuid(),
                TenantId = Guid.NewGuid(),
                TenantName = "Tatra Ski Aktywna",
                Status = "Confirmed",
                PaymentStatus = "DepositPaid",
                RentalType = RentalTypeDto.Daily,
                StartDateUtc = nowUtc.AddDays(1),
                EndDateUtc = nowUtc.AddDays(3),
                TotalAmount = 240m,
                DepositAmount = 60m,
                Items = [new MyRentalItemDto { ProductId = Guid.NewGuid(), ProductName = "Narty Hero", Quantity = 1, DailyPrice = 120m, TotalPrice = 240m }]
            },
            new()
            {
                Id = Guid.NewGuid(),
                TenantId = Guid.NewGuid(),
                TenantName = "Mazury Kayak Zakończona",
                Status = "Completed",
                PaymentStatus = "DepositRefunded",
                RentalType = RentalTypeDto.Daily,
                StartDateUtc = nowUtc.AddDays(-5),
                EndDateUtc = nowUtc.AddDays(-3),
                ReturnedAtUtc = nowUtc.AddDays(-3),
                TotalAmount = 180m,
                PaidAmount = 180m,
                DepositAmount = 50m,
                Items = [new MyRentalItemDto { ProductId = Guid.NewGuid(), ProductName = "Kajak Tour", Quantity = 1, DailyPrice = 90m, TotalPrice = 180m }]
            }
        });
        Services.AddSingleton(api.Object);

        var cut = Render<MyRentals>();
        cut.WaitForAssertion(() => cut.FindAll(".rental-card").Should().HaveCount(2));

        var chips = cut.FindAll("button.rentals-filter-chip");
        chips.Should().HaveCount(4);
        chips[0].TextContent.Should().Contain("Wszystkie (2)");

        // Filtr "Zakończone"
        chips[2].Click();
        cut.WaitForAssertion(() =>
        {
            var cards = cut.FindAll(".rental-card");
            cards.Should().ContainSingle();
            cards[0].TextContent.Should().Contain("Mazury Kayak Zakończona");
        });

        // Filtr "Anulowane" (0 wyników) -> pusty stan z przyciskiem "Pokaż wszystkie"
        cut.FindAll("button.rentals-filter-chip")[3].Click();
        cut.WaitForAssertion(() =>
        {
            cut.FindAll(".rental-card").Should().BeEmpty();
            cut.Markup.Should().Contain("Brak wypożyczeń w wybranym filtrze");
        });

        var resetBtn = cut.FindAll("button").First(b => b.TextContent.Contains("Pokaż wszystkie", StringComparison.Ordinal));
        resetBtn.Click();
        cut.WaitForAssertion(() => cut.FindAll(".rental-card").Should().HaveCount(2));
    }

    [Fact]
    public void RentalDetails_ShowsPickupPassForUpcomingRental_AndExplicitCancelledStepOnTimeline()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddMudServices();

        var confirmedId = Guid.Parse("a1b2c3d4-1111-4222-8333-444455556666");
        var cancelledId = Guid.Parse("f9e8d7c6-1111-4222-8333-444455556666");
        var api = new Mock<IApiService>();
        api.Setup(x => x.GetMyRentalsAsync(It.IsAny<string?>(), It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<Guid?>()))
            .ReturnsAsync(new List<MyRentalDto>
        {
            new()
            {
                Id = confirmedId,
                TenantId = Guid.NewGuid(),
                TenantName = "Bike Spot Gdańsk",
                MarketplaceOrderNumber = "RS-20260715-ABCD1234",
                Status = "Confirmed",
                PaymentStatus = "DepositPaid",
                RentalType = RentalTypeDto.Daily,
                StartDateUtc = new DateTime(2026, 7, 20, 8, 0, 0, DateTimeKind.Utc),
                EndDateUtc = new DateTime(2026, 7, 22, 16, 0, 0, DateTimeKind.Utc),
                TotalAmount = 200m,
                DepositAmount = 50m,
                Items = []
            },
            new()
            {
                Id = cancelledId,
                TenantId = Guid.NewGuid(),
                TenantName = "Bike Spot Gdańsk",
                Status = "Cancelled",
                PaymentStatus = "Refunded",
                RentalType = RentalTypeDto.Daily,
                StartDateUtc = new DateTime(2026, 7, 20, 8, 0, 0, DateTimeKind.Utc),
                EndDateUtc = new DateTime(2026, 7, 22, 16, 0, 0, DateTimeKind.Utc),
                TotalAmount = 200m,
                DepositAmount = 50m,
                Items = []
            }
        });
        Services.AddSingleton(api.Object);

        var confirmedView = Render<RentalDetails>(p => p.Add(x => x.Id, confirmedId));
        confirmedView.WaitForAssertion(() =>
        {
            confirmedView.Markup.Should().Contain("Karta odbioru rezerwacji");
            confirmedView.Markup.Should().Contain("#A1B2C3D4");
            confirmedView.Markup.Should().Contain("RS-20260715-ABCD1234");
        });

        var cancelledView = Render<RentalDetails>(p => p.Add(x => x.Id, cancelledId));
        cancelledView.WaitForAssertion(() =>
        {
            cancelledView.Markup.Should().NotContain("Karta odbioru rezerwacji");
            cancelledView.Markup.Should().Contain("Rezerwacja została anulowana przed zakończeniem wynajmu");
        });
    }

    [Fact]
    public void ScoreBar_RendersAccessibleAriaLabelOnProgressBar()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddMudServices();

        var cut = Render<ScoreBar>(p => p
            .Add(x => x.Label, "Jakość sprzętu")
            .Add(x => x.Value, 9.4));

        var progressBar = cut.Find("[role='progressbar']");
        var ariaLabel = progressBar.GetAttribute("aria-label");
        ariaLabel.Should().NotBeNullOrWhiteSpace();
        ariaLabel.Should().Contain("Jakość sprzętu");
        ariaLabel.Should().Contain("na 10");
    }

    [Fact]
    public void ClientShellNavigation_ThemeToggleButton_SwitchesClientThemeServiceAndPersistsStorageKey()
    {
        SetRendererInfo(new Microsoft.AspNetCore.Components.RendererInfo("Server", true));
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddMudServices();
        Services.AddAuthorizationCore();

        var cartService = new Mock<ICartService>();
        cartService.Setup(x => x.GetCart()).Returns(new SportRental.Shared.Models.Cart());
        Services.AddSingleton(cartService.Object);

        var config = new ConfigurationBuilder().Build();
        var customerSession = new Mock<ICustomerSessionService>();
        var api = new Mock<IApiService>();
        var httpClient = new HttpClient { BaseAddress = new Uri("http://localhost/") };
        var authProvider = new StaticAnonymousAuthStateProvider();
        Services.AddSingleton<AuthenticationStateProvider>(authProvider);
        Services.AddSingleton<IConfiguration>(config);
        Services.AddSingleton(customerSession.Object);
        Services.AddSingleton(api.Object);
        Services.AddSingleton(new AuthService(httpClient, authProvider, customerSession.Object, config));

        var themeService = new ClientThemeService();
        Services.AddSingleton(themeService);

        var cut = Render<ClientShellNavigation>();
        themeService.IsDarkMode.Should().BeFalse();

        var toggle = cut.Find("button.sr-theme-toggle");
        toggle.GetAttribute("aria-label").Should().Be("Przełącz motyw");
        toggle.Click();

        cut.WaitForAssertion(() => themeService.IsDarkMode.Should().BeTrue());
        JSInterop.Invocations.Should().Contain(inv =>
            inv.Identifier == "localStorage.setItem"
            && inv.Arguments.Count >= 2
            && Equals(inv.Arguments[0], ClientThemeService.StorageKey)
            && Equals(inv.Arguments[1], "1"));
    }

    [Fact]
    public void ContactPage_PrefillsCustomerSessionData_WhenCustomerIsLoggedIn()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddMudServices();

        var tenantId = Guid.NewGuid();
        var api = new Mock<IApiService>();
        api.Setup(x => x.GetTenantLocationsAsync()).ReturnsAsync(new List<TenantLocationDto>
        {
            new() { TenantId = tenantId, TenantName = "RentSpot Zakopane", City = "Zakopane" }
        });
        Services.AddSingleton(api.Object);

        var localStorage = new Mock<ILocalStorageService>();
        Services.AddSingleton(new TenantService(
            new HttpClient { BaseAddress = new Uri("http://localhost/") },
            localStorage.Object));

        var customerSession = new Mock<ICustomerSessionService>();
        customerSession.Setup(x => x.GetCustomerAsync()).ReturnsAsync(new CustomerDto
        {
            Id = Guid.NewGuid(),
            FullName = "Anna Nowak",
            Email = "anna.nowak@example.test",
            PhoneNumber = "+48 600 700 800"
        });
        Services.AddSingleton(customerSession.Object);

        Render<MudBlazor.MudPopoverProvider>();
        var cut = Render<Contact>();

        cut.WaitForAssertion(() =>
        {
            cut.Find("#name").GetAttribute("value").Should().Be("Anna Nowak");
            cut.Find("#email").GetAttribute("value").Should().Be("anna.nowak@example.test");
            cut.Find("#phone").GetAttribute("value").Should().Be("+48 600 700 800");
        });
    }

    [Fact]
    public void ClientMudTheme_LightAndDarkPalettes_MeetWcag21AaContrastRatio()
    {
        var light = ClientMudTheme.Default.PaletteLight;
        var dark = ClientMudTheme.Default.PaletteDark;

        ContrastRatio(light.Primary, light.PrimaryContrastText).Should().BeGreaterThanOrEqualTo(4.5);
        ContrastRatio(light.Secondary, light.SecondaryContrastText).Should().BeGreaterThanOrEqualTo(4.5);
        ContrastRatio(light.Success, light.SuccessContrastText).Should().BeGreaterThanOrEqualTo(4.5);
        ContrastRatio(light.Warning, light.WarningContrastText).Should().BeGreaterThanOrEqualTo(4.5);
        ContrastRatio(light.Error, light.ErrorContrastText).Should().BeGreaterThanOrEqualTo(4.5);
        ContrastRatio(light.TextPrimary, light.Surface).Should().BeGreaterThanOrEqualTo(7.0);

        ContrastRatio(dark.Primary, dark.PrimaryContrastText).Should().BeGreaterThanOrEqualTo(4.5);
        ContrastRatio(dark.Secondary, dark.SecondaryContrastText).Should().BeGreaterThanOrEqualTo(4.5);
        ContrastRatio(dark.Success, dark.SuccessContrastText).Should().BeGreaterThanOrEqualTo(4.5);
        ContrastRatio(dark.Warning, dark.WarningContrastText).Should().BeGreaterThanOrEqualTo(4.5);
        ContrastRatio(dark.Error, dark.ErrorContrastText).Should().BeGreaterThanOrEqualTo(4.5);
        ContrastRatio(dark.TextPrimary, dark.Surface).Should().BeGreaterThanOrEqualTo(7.0);
        ContrastRatio(dark.TextSecondary, dark.Surface).Should().BeGreaterThanOrEqualTo(4.5);
    }

    private static double ContrastRatio(MudColor fg, MudColor bg)
    {
        var l1 = RelativeLuminance(fg);
        var l2 = RelativeLuminance(bg);
        var lighter = Math.Max(l1, l2);
        var darker = Math.Min(l1, l2);
        return (lighter + 0.05) / (darker + 0.05);
    }

    private static double RelativeLuminance(MudColor c)
    {
        static double Channel(byte v)
        {
            var s = v / 255.0;
            return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }

        return 0.2126 * Channel(c.R) + 0.7152 * Channel(c.G) + 0.0722 * Channel(c.B);
    }

    private sealed class StaticAnonymousAuthStateProvider : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync() =>
            Task.FromResult(new AuthenticationState(new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity())));
    }
}
