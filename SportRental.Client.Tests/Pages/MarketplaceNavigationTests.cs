using System.Security.Claims;
using Bunit;
using AwesomeAssertions;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using MudBlazor.Services;
using SportRental.Client.Layout;
using SportRental.Client.Services;
using SportRental.Shared.Models;
using SportRental.Shared.Services;

namespace SportRental.Client.Tests.Pages;

public sealed class MarketplaceNavigationTests : AsyncBunitContext
{
    private readonly Mock<ICartService> _cart = new();
    private readonly Mock<IApiService> _api = new();
    private readonly Mock<IGoodsApi> _goods = new();
    private readonly Accounts _accounts = new();

    public MarketplaceNavigationTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddMudServices();
        Services.AddAuthorizationCore();
        Services.AddSingleton<AuthenticationStateProvider>(_accounts);
        Services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        Services.AddSingleton<ICustomerSessionService, CustomerSessionService>();
        Services.AddSingleton(_cart.Object);
        Services.AddSingleton(_api.Object);
        Services.AddSingleton(_goods.Object);
        Services.AddSingleton<ClientThemeService>();
        Services.AddSingleton(new HttpClient { BaseAddress = new Uri("http://localhost/") });
        Services.AddSingleton<AuthService>();
        SetRendererInfo(new RendererInfo("Server", true));
        _cart.Setup(c => c.GetCart()).Returns(new Cart());
        Offer(0);
    }

    private void Offer(int count) =>
        _goods.Setup(o => o.ReadAsync(null, null, null, 1, It.IsAny<CancellationToken>())).ReturnsAsync(new SaleProductPage([], count));

    [Theory]
    [InlineData(0, 0)]
    [InlineData(3, 2)]
    public void GoodsAppearInTheMenuOnlyWhenAShopSellsSomething(int offered, int links)
    {
        Offer(offered);

        var page = Render<ClientShellNavigation>();

        page.WaitForAssertion(() => _goods.Verify(o => o.ReadAsync(null, null, null, 1, It.IsAny<CancellationToken>()), Times.Once()));
        page.WaitForAssertion(() => page.FindAll(".sr-header-nav a[href='goods'], .sr-sidebar-link[href='goods']").Should().HaveCount(links));
    }

    [Fact]
    public async Task SwitchingCatalogAndMap_PreservesOnlyCurrentPublicFiltersInBothMenus()
    {
        var nav = Services.GetRequiredService<NavigationManager>();
        nav.NavigateTo("products?category=Rowery&search=Las%20i%20woda&userLat=52&userLon=18&unknown=raw");
        var page = Render<ClientShellNavigation>();
        void Links(string start, string href)
        {
            page.Find($".sr-header-nav a[href^='{start}']").GetAttribute("href").Should().Be(href);
            page.FindAll($".sr-sidebar-link[href^='{start}']").Select(a => a.GetAttribute("href"))
                .Should().NotBeEmpty().And.OnlyContain(url => url == href);
        }

        page.WaitForAssertion(() => Links("map", "map?search=Las%20i%20woda&category=Rower"));
        await page.InvokeAsync(() => nav.NavigateTo("products?city=Gdynia&page=2"));
        page.WaitForAssertion(() => Links("map", "map?page=2&city=Gdynia"));
        await page.InvokeAsync(() => nav.NavigateTo("map?page=2&city=Gdynia"));
        page.WaitForAssertion(() => Links("products", "products?page=2&city=Gdynia"));
        await page.InvokeAsync(() => nav.NavigateTo($"products/{Guid.NewGuid():D}?city=Gdynia&page=2&tariff=hourly"));
        page.WaitForAssertion(() =>
        {
            Links("map", "map?page=2&city=Gdynia");
            Links("products", "products?page=2&city=Gdynia");
            var menus = page.FindAll(".sr-header-nav a[href^='products'], .sr-sidebar-link[href^='products']");
            menus.Should().HaveCountGreaterThanOrEqualTo(2);
            menus.Should().OnlyContain(link => link.ClassList.Contains("active") && link.GetAttribute("aria-current") == "location");
            page.FindAll("a[href^='map'].active, a[href^='map'][aria-current]").Should().BeEmpty();
        });
        var pickup = SportRental.Shared.Time.PolishRentalTime.TodayLocal.AddDays(6).AddHours(9);
        var filter = $"pickup={pickup:yyyy-MM-dd}T09%3A00&returnAt={pickup:yyyy-MM-dd}T17%3A00";
        await page.InvokeAsync(() => nav.NavigateTo($"map?{filter}"));
        page.WaitForAssertion(() =>
        {
            Links("products", $"products?{filter}");
            Links("map", "map");
            page.Find(".sr-header-nav a[href='map']").ClassList.Should().Contain("active");
            page.Find(".sr-header-nav a[href='map']").GetAttribute("aria-current").Should().Be("page");
        });
        await page.Find(".sr-menu-btn").ClickAsync();
        var drawerLink = page.Find("#client-mobile-drawer a[href^='products']");
        drawerLink.GetAttribute("href").Should().Be($"products?{filter}");
        await drawerLink.ClickAsync();
        page.WaitForAssertion(() => page.FindAll("#client-mobile-drawer").Should().BeEmpty());

        await page.InvokeAsync(() => nav.NavigateTo("products/?city=Gdynia#results"));
        page.WaitForAssertion(() =>
        {
            Links("map", "map?city=Gdynia");
            page.Find(".sr-header-nav a[href='products']").GetAttribute("aria-current").Should().Be("page");
        });
        await page.InvokeAsync(() => nav.NavigateTo("products/unknown?city=Gdynia"));
        page.WaitForAssertion(() =>
        {
            Links("map", "map");
            page.FindAll(".sr-header-nav a[aria-current]").Should().BeEmpty();
        });
        await page.InvokeAsync(() => nav.NavigateTo("contact?search=inne"));
        page.WaitForAssertion(() =>
        {
            Links("map", "map");
            Links("products", "products");
        });
    }

    [Fact]
    public async Task ClosingBeforeCartHydrates_DoesNotInitializeEitherHeaderAfterDisposal()
    {
        var loading = new TaskCompletionSource();
        _cart.Setup(c => c.EnsureLoadedAsync()).Returns(loading.Task);
        var shell = Render<ClientShellNavigation>();
        Render<HomeNavigation>();
        _cart.Verify(c => c.EnsureLoadedAsync(), Times.Exactly(2));

        await DisposeComponentsAsync();
        await shell.InvokeAsync(() => loading.SetResult());
        _cart.VerifyRemove(c => c.CartChanged -= It.IsAny<EventHandler>(), Times.Exactly(2));
        JSInterop.Invocations.Should().NotContain(call =>
            call.Identifier == "rentSpotHomeLayout.attachScroll" || call.Identifier == "window.rsApplyTheme");
    }

    [Fact]
    public async Task UpdatingProfile_NotifiesBothMenusWithoutAnotherLookupOrWrite()
    {
        var customer = new CustomerDto { Id = Guid.NewGuid(), Email = "test@example.test", FullName = "Jan Testowy" };
        _accounts.Change(customer);
        _api.SetupSequence(s => s.GetCustomerAsync(customer.Id))
            .ReturnsAsync(customer).ThrowsAsync(new HttpRequestException("Unexpected repeat"));
        var page = Render<ClientShellNavigation>();
        page.WaitForAssertion(() => page.Find(".sr-sidebar-user-name").TextContent.Should().Be(customer.FullName));
        await page.Find(".sr-menu-btn").ClickAsync();

        var session = Services.GetRequiredService<ICustomerSessionService>();
        await page.InvokeAsync(() => session.SetCustomerAsync(new CustomerDto
        {
            Id = customer.Id, Email = customer.Email, FullName = "Jan Po Zmianie"
        }));
        page.WaitForAssertion(() =>
            page.FindAll(".sr-sidebar-user-name").Select(n => n.TextContent).Should().Equal("Jan Po Zmianie", "Jan Po Zmianie"));
        _api.Verify(s => s.GetCustomerAsync(customer.Id), Times.Once);
        _api.Verify(s => s.FindCustomerByEmailAsync(It.IsAny<string>()), Times.Never);
        JSInterop.Invocations.Count(call => call.Identifier == "sessionStorage.setItem").Should().Be(2);

        await page.InvokeAsync(() => session.ClearAsync());
        page.FindAll(".sr-sidebar-user-name").Select(n => n.TextContent).Should().OnlyContain(label => label == "Konto klienta");
        _api.Verify(s => s.GetCustomerAsync(customer.Id), Times.Once);
    }

    [Fact]
    public async Task LateCustomerRead_AfterSignOutCannotRestoreThePreviousSidebar()
    {
        var customer = new CustomerDto { Id = Guid.NewGuid(), Email = "test@example.test", FullName = "Jan Testowy" };
        var loading = new TaskCompletionSource<CustomerDto?>();
        _accounts.Change(customer);
        _api.Setup(s => s.GetCustomerAsync(customer.Id)).Returns(loading.Task);
        var page = Render<ClientShellNavigation>();
        _api.Verify(s => s.GetCustomerAsync(customer.Id), Times.Once);
        await page.InvokeAsync(() => _accounts.Change(null));
        await page.InvokeAsync(() => loading.SetResult(customer));

        page.WaitForElement(".sr-header-login");
        page.FindAll(".sr-sidebar-user-name").Should().BeEmpty();
        JSInterop.Invocations.Should().NotContain(call => call.Identifier == "sessionStorage.setItem");
        page.Markup.Should().NotContain(customer.Email);
    }

    [Fact]
    public async Task HomeScrollHandler_IsAttachedAndRemovedByTheSameOwner()
    {
        Render<HomeNavigation>();
        var attach = JSInterop.Invocations.Single(call => call.Identifier == "rentSpotHomeLayout.attachScroll");
        await DisposeComponentsAsync();
        var detach = JSInterop.Invocations.Single(call => call.Identifier == "rentSpotHomeLayout.detachScroll");
        detach.Arguments[0].Should().Be(attach.Arguments[0]);
    }

    [Fact]
    public async Task ChangeAccount_PrefersTheLatestSavedProfileOverAnOlderRequest()
    {
        var old = new CustomerDto { Id = Guid.NewGuid(), Email = "test@example.test", FullName = "Poprzednie dane" };
        var pending = new TaskCompletionSource<CustomerDto?>();
        _api.Setup(s => s.GetCustomerAsync(old.Id)).Returns(pending.Task);
        var page = Render<ClientShellNavigation>();
        await page.InvokeAsync(() => _accounts.Change(old));
        _api.Verify(s => s.GetCustomerAsync(old.Id), Times.Once);
        var session = Services.GetRequiredService<ICustomerSessionService>();
        await page.InvokeAsync(() => session.SetCustomerAsync(new CustomerDto
        {
            Id = old.Id, Email = old.Email, FullName = "Aktualne dane"
        }));
        await page.InvokeAsync(() => pending.SetResult(old));
        page.WaitForAssertion(() => page.Find(".sr-sidebar-user-name").TextContent.Should().Be("Aktualne dane"));
        JSInterop.Invocations.Count(call => call.Identifier == "sessionStorage.setItem").Should().Be(1);
        _api.Verify(s => s.GetCustomerAsync(old.Id), Times.Once);
    }

    private sealed class Accounts : AuthenticationStateProvider
    {
        private AuthenticationState _state = new(new ClaimsPrincipal(new ClaimsIdentity()));
        public override Task<AuthenticationState> GetAuthenticationStateAsync() => Task.FromResult(_state);

        internal void Change(CustomerDto? customer)
        {
            var identity = customer is null ? new ClaimsIdentity() : new ClaimsIdentity(
            [
                new Claim("customer-id", customer.Id.ToString()),
                new Claim(ClaimTypes.Email, customer.Email)
            ], "Customer");
            _state = new AuthenticationState(new ClaimsPrincipal(identity));
            NotifyAuthenticationStateChanged(Task.FromResult(_state));
        }
    }
}
