using Bunit;
using AwesomeAssertions;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using MudBlazor.Services;
using SportRental.Client.Pages;
using SportRental.Shared.Models;
using SportRental.Shared.Services;

namespace SportRental.Client.Tests.Pages;

public sealed class CatalogNavigationTests : AsyncBunitContext
{
    // A server-side component can send two edits before the browser echoes
    // either URL. Control those acknowledgements independently of API replies.
    private sealed class Browser : NavigationManager
    {
        public Browser() => Initialize("https://example.test/shop/", "https://example.test/shop/map?search=narty");
        public List<string> Pending { get; } = [];

        protected override void NavigateToCore(string uri, NavigationOptions options)
        {
            options.ReplaceHistoryEntry.Should().BeTrue();
            Pending.Add(uri);
        }

        public void Arrive(string path)
        {
            Uri = ToAbsoluteUri(path).AbsoluteUri;
            NotifyLocationChanged(isInterceptedLink: false);
        }
    }

    private readonly Browser _browser = new();
    private readonly Mock<IApiService> _api = new(MockBehavior.Strict);

    public CatalogNavigationTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        JSInterop.Setup<bool>("leafletMap.initMap", _ => true).SetResult(true);
        Services.AddMudServices();
        Services.AddSingleton<NavigationManager>(_browser);
        Services.AddSingleton(_api.Object);
        SetRendererInfo(new RendererInfo("Server", true));
    }

    [Fact]
    public async Task RapidFilterRoundTrip_LateBrowserAcknowledgementsCannotReopenAnOldSearch()
    {
        var requests = new List<string>();
        _api.Setup(a => a.GetCatalogMapAsync(It.IsAny<ProductFilterRequest>(), It.IsAny<CancellationToken>()))
            .Callback<ProductFilterRequest, CancellationToken>((filter, _) => requests.Add(filter.ToMapPath()))
            .ReturnsAsync(new CatalogMapResponse());
        var page = Render<Map>();
        page.Find("input[type=checkbox]").Change(true);
        page.Find("input[type=checkbox]").Change(false);
        _browser.Pending.Should().Equal("map?search=narty&available=true");
        requests.Should().Equal("map?search=narty", "map?search=narty&available=true", "map?search=narty");

        await page.InvokeAsync(() => _browser.Arrive(_browser.Pending[0]));
        _browser.Pending.Should().Equal("map?search=narty&available=true", "map?search=narty");
        page.Find("input[type=checkbox]").HasAttribute("checked").Should().BeFalse();
        await page.InvokeAsync(() => _browser.Arrive(_browser.Pending[1]));
        requests.Should().HaveCount(3);
        await page.InvokeAsync(() => _browser.Arrive("map?search=kajak"));
        requests.Should().HaveCount(4);
        requests.Last().Should().Be("map?search=kajak");
    }

    [Fact]
    public async Task RepeatedTarget_CoalescesWritesWithoutSwallowingTheNextBackAction()
    {
        _api.Setup(a => a.GetCatalogMapAsync(It.IsAny<ProductFilterRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CatalogMapResponse());
        var page = Render<Map>();
        foreach (var value in new[] { true, false, true })
            page.Find("input[type=checkbox]").Change(value);

        _browser.Pending.Should().Equal("map?search=narty&available=true");
        await page.InvokeAsync(() => _browser.Arrive(_browser.Pending[0]));
        page.Find("input[type=checkbox]").HasAttribute("checked").Should().BeTrue();
        await page.InvokeAsync(() => _browser.Arrive("map?search=narty"));
        page.Find("input[type=checkbox]").HasAttribute("checked").Should().BeFalse();
        _api.Verify(a => a.GetCatalogMapAsync(It.IsAny<ProductFilterRequest>(), It.IsAny<CancellationToken>()),
            Times.Exactly(5));
    }

    [Fact]
    public async Task FragmentChangeDoesNotCancelAnEditButAnIndependentSearchDoes()
    {
        _api.Setup(a => a.GetCatalogMapAsync(It.IsAny<ProductFilterRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CatalogMapResponse());
        var page = Render<Map>();
        page.Find("input[type=checkbox]").Change(true);
        await page.InvokeAsync(() => _browser.Arrive("map?search=narty#map-results"));
        page.Render();
        page.Find("input[type=checkbox]").HasAttribute("checked").Should().BeTrue();
        await page.InvokeAsync(() => _browser.Arrive("map?search=deska&pickup=invalid"));
        page.Find(".period-error").TextContent.Should().NotBeNullOrWhiteSpace();
        page.Find("input[type=checkbox]").HasAttribute("checked").Should().BeFalse();
        _api.Verify(a => a.GetCatalogMapAsync(It.IsAny<ProductFilterRequest>(), It.IsAny<CancellationToken>()),
            Times.Exactly(2));
    }

    [Fact]
    public async Task CancelledBrowserWrite_LeavesANewerLinkInControl()
    {
        var gate = JSInterop.Setup<bool?>("srReplaceCatalogQuery", _ => true);
        _api.Setup(a => a.GetCatalogMapAsync(It.IsAny<ProductFilterRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CatalogMapResponse());
        var page = Render<Map>();
        var clicked = page.Find("input[type=checkbox]").ChangeAsync(new ChangeEventArgs { Value = true });
        page.WaitForAssertion(() =>
            JSInterop.Invocations.Single(i => i.Identifier == "srReplaceCatalogQuery").Arguments.Should()
                .Equal("map?search=narty", "map?search=narty&available=true"));
        await page.InvokeAsync(() => _browser.Arrive("map?search=deska"));
        gate.SetResult(false);
        await clicked;
        page.Find(".map-filters").TextContent.Should().Contain("deska");
        page.Find("input[type=checkbox]").HasAttribute("checked").Should().BeFalse();
        _browser.Pending.Should().BeEmpty();
        _browser.Uri.Should().EndWith("map?search=deska");
    }

    [Fact]
    public async Task LeaveForRootDuringARequest_CancelsItAndIgnoresItsLateResult()
    {
        var pending = new TaskCompletionSource<CatalogMapResponse>();
        CancellationToken token = default;
        _api.Setup(a => a.GetCatalogMapAsync(It.IsAny<ProductFilterRequest>(), It.IsAny<CancellationToken>()))
            .Callback<ProductFilterRequest, CancellationToken>((_, ct) => token = ct)
            .Returns(pending.Task);
        var page = Render<Map>();
        page.WaitForAssertion(() => token.CanBeCanceled.Should().BeTrue());
        var before = JSInterop.Invocations.Count(i => i.Identifier == "leafletMap.addShopMarkers");
        await page.InvokeAsync(() => _browser.Arrive(""));
        token.IsCancellationRequested.Should().BeTrue();
        await page.InvokeAsync(() => pending.SetResult(new CatalogMapResponse
        {
            Shops = [new CatalogShopDto { TenantId = Guid.NewGuid(), TenantName = "Poprzedni punkt", ProductCount = 1 }]
        }));
        page.FindAll(".map-shop").Should().BeEmpty();
        _api.Verify(a => a.GetCatalogMapAsync(It.IsAny<ProductFilterRequest>(), It.IsAny<CancellationToken>()), Times.Once);
        JSInterop.Invocations.Count(i => i.Identifier == "leafletMap.addShopMarkers").Should().Be(before);
    }
}
