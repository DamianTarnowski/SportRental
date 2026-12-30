using Bunit;
using AwesomeAssertions;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using MudBlazor.Services;
using SportRental.Client.Pages;
using SportRental.Shared.Models;
using SportRental.Shared.Services;
using SportRental.Shared.Time;

namespace SportRental.Client.Tests.Pages;

public sealed class MapLocationTests : AsyncBunitContext
{
    private readonly Mock<IApiService> _api = new(MockBehavior.Strict);

    public MapLocationTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddMudServices();
        Services.AddSingleton(_api.Object);
        SetRendererInfo(new RendererInfo("Server", true));
    }

    [Fact]
    public async Task SearchRefresh_AfterALoadErrorStillWorksWithUnrelatedParameters()
    {
        Services.GetRequiredService<NavigationManager>().NavigateTo("map?search=rower&extra=1#map-results");
        _api.SetupSequence(a => a.GetCatalogMapAsync(It.IsAny<ProductFilterRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("offline")).ReturnsAsync(new CatalogMapResponse());
        var page = Render<Map>();
        page.Find(".map-results [role='alert']").Should().NotBeNull();
        await page.Find("form.map-search").SubmitAsync();
        page.WaitForAssertion(() => page.Find(".map-total").TextContent.Should().Contain("Brak pasujących wypożyczalni"));
        _api.Verify(a => a.GetCatalogMapAsync(It.Is<ProductFilterRequest>(f => f.Search == "rower"), It.IsAny<CancellationToken>()),
            Times.Exactly(2));
    }

    [Fact]
    public async Task LeavingTheMap_DoesNotReadTheDestinationQueryOrRedrawMarkers()
    {
        var nav = Services.GetRequiredService<NavigationManager>();
        nav.NavigateTo("map?search=rower");
        _api.Setup(a => a.GetCatalogMapAsync(It.IsAny<ProductFilterRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CatalogMapResponse());
        JSInterop.Setup<bool>("leafletMap.initMap", _ => true).SetResult(true);
        var page = Render<Map>();
        var before = JSInterop.Invocations.Count(i => i.Identifier == "leafletMap.addShopMarkers");
        await page.InvokeAsync(() => nav.NavigateTo("products?search=narty"));
        _api.Verify(a => a.GetCatalogMapAsync(It.IsAny<ProductFilterRequest>(), It.IsAny<CancellationToken>()), Times.Once);
        JSInterop.Invocations.Count(i => i.Identifier == "leafletMap.addShopMarkers").Should().Be(before);
    }

    [Fact]
    public void CatalogMap_ShowsOnlyLocationsWithPublishedProducts()
    {
        _api.Setup(service => service.GetCatalogMapAsync(It.IsAny<ProductFilterRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CatalogMapResponse { Shops =
            [
                new CatalogShopDto
                {
                    TenantId = Guid.NewGuid(),
                    TenantName = "Aktywna wypożyczalnia",
                    Lat = 52.1,
                    Lon = 21.0,
                    ProductCount = 3
                },
                new CatalogShopDto
                {
                    TenantId = Guid.NewGuid(),
                    TenantName = "Pusty punkt kontaktowy",
                    Lat = 51.1,
                    Lon = 19.0,
                    ProductCount = 0
                }
            ] });

        var component = Render<Map>();

        component.WaitForAssertion(() =>
        {
            component.Markup.Should().Contain("Aktywna wypożyczalnia");
            component.Markup.Should().Contain("3 produkty w katalogu");
            component.Markup.Should().NotContain("Pusty punkt kontaktowy");
            component.Find("section.map-page[aria-labelledby='map-page-title']").Should().NotBeNull();
            component.FindAll("main").Should().BeEmpty("the shared layout owns the single main landmark");
            component.Find("h1#map-page-title").TextContent.Should().Be("Mapa wypożyczalni");
        });
    }

    [Fact]
    public async Task MapReadyBeforeLocations_ShowsMarkersOnceTheCatalogResponds()
    {
        JSInterop.Setup<bool>("leafletMap.initMap", _ => true).SetResult(true);
        var pending = new TaskCompletionSource<CatalogMapResponse>();
        _api.Setup(service => service.GetCatalogMapAsync(It.IsAny<ProductFilterRequest>(), It.IsAny<CancellationToken>())).Returns(pending.Task);

        var page = Render<Map>();
        page.WaitForAssertion(() => JSInterop.Invocations.Should().Contain(i => i.Identifier == "leafletMap.initMap"));
        await page.InvokeAsync(() => pending.SetResult(new CatalogMapResponse { Shops =
        [
            new CatalogShopDto
            {
                TenantId = Guid.NewGuid(), TenantName = "Aktywny punkt", ProductCount = 2,
                Lat = 54.5, Lon = 18.5
            }
        ] }));

        page.WaitForAssertion(() =>
        {
            page.Markup.Should().Contain("Aktywny punkt");
            var call = JSInterop.Invocations.Last(i => i.Identifier == "leafletMap.addShopMarkers");
            System.Text.Json.JsonSerializer.Serialize(call.Arguments[1]).Should().Contain("Aktywny punkt");
        });
        var owner = JSInterop.Invocations.Single(i => i.Identifier == "leafletMap.initMap").Arguments.Last();
        await DisposeComponentsAsync();
        JSInterop.Invocations.Single(i => i.Identifier == "leafletMap.destroyMap").Arguments.Last().Should().Be(owner);
    }

    [Fact]
    public void SelectLocation_FocusesMarkerAndOpensItsPopup()
    {
        JSInterop.Setup<bool>("leafletMap.initMap", _ => true).SetResult(true);
        var tenantId = Guid.NewGuid();

        _api.Setup(service => service.GetCatalogMapAsync(It.IsAny<ProductFilterRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CatalogMapResponse { Shops =
            [
                new CatalogShopDto
                {
                    TenantId = tenantId,
                    TenantName = "Wypożyczalnia z markerem",
                    Lat = 52.1,
                    Lon = 21.0,
                    ProductCount = 1
                }
            ] });

        var component = Render<Map>();
        component.WaitForElement("button");
        component.FindAll("button")
            .Single(button => button.TextContent.Contains("Pokaż na mapie", StringComparison.Ordinal))
            .Click();

        component.WaitForAssertion(() =>
            JSInterop.Invocations.Should().Contain(invocation =>
                invocation.Identifier == "leafletMap.focusShopMarker" &&
                invocation.Arguments.Contains(tenantId)));
    }

    [Fact]
    public async Task ClearLocation_RemovesPersistedJavaScriptLocation()
    {
        _api.Setup(service => service.GetCatalogMapAsync(It.IsAny<ProductFilterRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CatalogMapResponse());

        var component = Render<Map>();
        await component.InvokeAsync(() => component.Instance.OnUserLocationChanged(50.1, 19.9));

        component.FindAll("button")
            .Single(button => button.TextContent.Contains("Wyczyść", StringComparison.Ordinal))
            .Click();

        JSInterop.Invocations.Should().Contain(invocation =>
            invocation.Identifier == "leafletMap.clearUserLocation");
        var token = Assert.IsType<string>(JSInterop.Invocations.Single(i => i.Identifier == "leafletMap.clearUserLocation").Arguments[1]);
        await component.InvokeAsync(() => component.Instance.OnUserLocationChanged(50.2, 19.8));
        await component.InvokeAsync(() => component.Instance.OnGeolocationError("unavailable"));
        component.FindAll(".map-position, .map-location .map-note").Should().BeEmpty();
        await component.InvokeAsync(() => component.Instance.OnUserLocationChanged(52.4, 17.7, token));
        component.FindAll(".map-position").Should().ContainSingle();
    }

    [Fact]
    public void SearchScope_OnlySharesPublicFiltersAndPreservesThePageOnReturn()
    {
        var pickup = PolishRentalTime.TodayLocal.AddDays(14).AddHours(9);
        var dropoff = pickup.AddDays(2);
        var uri = $"map?page=3&sort=period-asc&search=Rower%20%26%20kask&city=%C5%81%C3%B3d%C5%BA" +
                  $"&pickup={RentalPeriod.Format(pickup)}&returnAt={RentalPeriod.Format(dropoff)}" +
                  "&available=true&userLat=52&userLon=18&pageSize=8&other=ignored";
        Services.GetRequiredService<NavigationManager>().NavigateTo(uri);
        var shop = Guid.NewGuid();
        var item = new CatalogShopDto
        {
            TenantId = shop, TenantName = "W mieście", Lat = 51.76, Lon = 19.46,
            ProductCount = 2, AvailableCount = 2, MinimumPrice = 49.75m
        };
        ProductFilterRequest? captured = null;
        _api.Setup(service => service.GetCatalogMapAsync(It.IsAny<ProductFilterRequest>(), It.IsAny<CancellationToken>()))
            .Callback<ProductFilterRequest, CancellationToken>((filter, _) => captured = filter)
            .ReturnsAsync(new CatalogMapResponse { Shops = [item] });
        JSInterop.Setup<bool>("leafletMap.initMap", _ => true).SetResult(true);
        var page = Render<Map>();
        page.WaitForElement(".map-shop-actions a");
        captured.Should().NotBeNull();
        captured!.Period!.PickupLocal.Should().Be(pickup);
        captured.Search.Should().Be("Rower & kask");
        captured.City.Should().Be("Łódź");
        captured.Available.Should().BeTrue();
        captured.Page.Should().Be(3);
        captured.UserLat.Should().BeNull();
        var query = (captured with { UserLat = 52, UserLon = 18, PageSize = 8 }).ToMapQueryString();
        query.Should().Contain("search=Rower%20%26%20kask").And.Contain("city=%C5%81%C3%B3d%C5%BA")
            .And.NotContain("userLat").And.NotContain("userLon").And.NotContain("page").And.NotContain("sort");
        var back = page.Find("a[data-testid='map-catalog']").GetAttribute("href");
        back.Should().Be(captured.ToCatalogPath()).And.Contain("page=3").And.NotContain("other");
        var expected = (captured with { TenantId = shop, Page = 1 }).ToCatalogPath();
        page.Find(".map-shop-actions a").GetAttribute("href").Should().Be(expected);
        page.Find(".map-shop-offer strong").TextContent.Should().Be("od 49,75 zł za termin");
        var markers = JSInterop.Invocations.Last(i => i.Identifier == "leafletMap.addShopMarkers");
        var location = System.Text.Json.JsonSerializer.SerializeToElement(markers.Arguments[1])[0];
        location.GetProperty("offerPath").GetString().Should().Be(expected);
        location.GetProperty("price").GetString().Should().Be("od 49,75 zł za termin");
        _api.Verify(a => a.GetCatalogMapAsync(It.IsAny<ProductFilterRequest>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public void IncompletePeriod_DoesNotAdvertiseDailyPricesAsAQuote()
    {
        Services.GetRequiredService<NavigationManager>().NavigateTo("map?returnAt=not-a-date&category=Narty");
        var page = Render<Map>();
        page.Find(".period-error").TextContent.Should().NotBeNullOrWhiteSpace();
        page.Find(".map-results").TextContent.Should().Contain("Popraw lub usuń termin");
        page.FindAll(".map-shop").Should().BeEmpty();
        _api.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Radius_ResortsAfterLocationChangesAndKeepsUnpinnedOffersReachable()
    {
        static CatalogShopDto Shop(string name, double? lon, decimal price) => new()
        {
            TenantId = Guid.NewGuid(), TenantName = name, ProductCount = 1, AvailableCount = 1,
            Lat = lon.HasValue ? 52 : null, Lon = lon, MinimumPrice = price
        };
        var first = Shop("Centrum", 19, 50m);
        var far = Shop("Las", 20, 45m);
        var missing = Shop("Rzeka", null, 25m);
        _api.Setup(a => a.GetCatalogMapAsync(It.IsAny<ProductFilterRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CatalogMapResponse { Shops = [first, far, missing] });
        JSInterop.Setup<bool>("leafletMap.initMap", _ => true).SetResult(true);

        var page = Render<Map>();
        string[] Names() => [.. page.FindAll(".map-shop h3").Select(h => h.TextContent)];
        Names().Should().Equal("Las", "Centrum", "Rzeka");
        page.FindAll(".map-shop-actions a").Count.Should().Be(3);
        page.FindAll(".map-shop-actions button").Count.Should().Be(2);

        await page.InvokeAsync(() => page.Instance.OnUserLocationChanged(52, 19.01));
        Names().Should().Equal("Centrum", "Las", "Rzeka");
        page.Find("select").Change("5");
        Names().Should().Equal("Centrum");
        await page.InvokeAsync(() => page.Instance.OnUserLocationChanged(52, 20.01));
        Names().Should().Equal("Las");
        page.Find(".map-position-buttons button:last-child").Click();
        Names().Should().Equal("Las", "Centrum", "Rzeka");
        page.FindAll(".map-distance").Should().BeEmpty();
        var owner = JSInterop.Invocations.Single(i => i.Identifier == "leafletMap.initMap").Arguments.Last();
        JSInterop.Invocations.Single(i => i.Identifier == "leafletMap.clearUserLocation").Arguments.Last().Should().Be(owner);
        _api.Verify(a => a.GetCatalogMapAsync(It.IsAny<ProductFilterRequest>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task LaterSearchWinsEvenWhenTheOlderResponseIgnoresCancellation()
    {
        var nav = Services.GetRequiredService<NavigationManager>();
        nav.NavigateTo("map?search=stara");
        var slow = new TaskCompletionSource<CatalogMapResponse>();
        var old = new CatalogShopDto { TenantId = Guid.NewGuid(), TenantName = "Stary punkt", ProductCount = 1 };
        var current = new CatalogShopDto { TenantId = Guid.NewGuid(), TenantName = "Nowy punkt", ProductCount = 2 };
        CancellationToken previous = default;
        _api.Setup(a => a.GetCatalogMapAsync(It.IsAny<ProductFilterRequest>(), It.IsAny<CancellationToken>()))
            .Returns<ProductFilterRequest, CancellationToken>((filter, ct) =>
            {
                if (filter.Search != "stara")
                    return Task.FromResult(new CatalogMapResponse { Shops = [current] });
                previous = ct;
                return slow.Task;
            });
        var page = Render<Map>();
        await page.InvokeAsync(() => nav.NavigateTo("map?search=nowa"));
        page.WaitForAssertion(() => page.Markup.Should().Contain("Nowy punkt"));
        previous.IsCancellationRequested.Should().BeTrue();
        await page.InvokeAsync(() => slow.SetResult(new CatalogMapResponse { Shops = [old] }));
        page.Find(".map-shop h3").TextContent.Should().Be("Nowy punkt");
    }

    [Fact]
    public void MissingPriceAndPolishNames_HaveTheSameOrderInAnotherBrowserCulture()
    {
        static CatalogShopDto Offer(string name, decimal? price) => new()
        {
            TenantId = Guid.NewGuid(), TenantName = name, ProductCount = 1, Lat = 52.13, Lon = 18.3,
            MinimumPrice = price, AvailableCount = price.HasValue ? 1 : 0
        };
        _api.Setup(a => a.GetCatalogMapAsync(It.IsAny<ProductFilterRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CatalogMapResponse
            {
                Shops = [Offer("Łąka", 80m), Offer("Akwen", null), Offer("Żagiel", 80m),
                    Offer("Lublin", 80m), Offer("Zorza", 80m), Offer("Las", 95m)]
            });
        var previous = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.GetCultureInfo("en-US");
            var page = Render<Map>();
            page.FindAll(".map-shop h3").Select(h => h.TextContent).Should()
                .Equal("Lublin", "Łąka", "Zorza", "Żagiel", "Las", "Akwen");
        }
        finally { System.Globalization.CultureInfo.CurrentCulture = previous; }
    }

    [Fact]
    public async Task ChangingAvailability_UsesTheSearchStillInTheInput()
    {
        var calls = new List<ProductFilterRequest>();
        _api.Setup(a => a.GetCatalogMapAsync(It.IsAny<ProductFilterRequest>(), It.IsAny<CancellationToken>()))
            .Callback<ProductFilterRequest, CancellationToken>((filter, _) => calls.Add(filter))
            .ReturnsAsync(new CatalogMapResponse());
        var page = Render<Map>();
        page.Find("input[type=search]").Input("  Deska SUP  ");
        await page.Find("input[type=checkbox]").ChangeAsync(new ChangeEventArgs { Value = true });
        page.WaitForAssertion(() =>
        {
            calls.Should().HaveCount(2);
            calls[1].Search.Should().Be("Deska SUP");
            calls[1].Available.Should().BeTrue();
            page.Find(".map-filters").TextContent.Should().Contain("Deska SUP");
        });
        var nav = Services.GetRequiredService<NavigationManager>();
        nav.Uri.Should().EndWith("map?search=Deska%20SUP&available=true");
    }

    [Fact]
    public void InterruptedTransport_OffersRetryWithoutClosingTheMap()
    {
        _api.SetupSequence(a => a.GetCatalogMapAsync(It.IsAny<ProductFilterRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OperationCanceledException())
            .ThrowsAsync(new NotSupportedException())
            .ReturnsAsync(new CatalogMapResponse());
        var page = Render<Map>();
        for (var i = 0; i < 2; i++)
        {
            page.Find(".map-results [role='alert']").TextContent.Should().Contain("Nie udało się pobrać ofert");
            page.Find(".map-results .map-link").Click();
        }
        page.Find(".map-total").TextContent.Should().Contain("Brak pasujących wypożyczalni");
        JSInterop.Invocations.Count(call => call.Identifier == "leafletMap.initMap").Should().Be(1);
    }

    [Fact]
    public void FailedLoad_HasARetrySeparateFromAnEmptyCatalog()
    {
        _api.SetupSequence(a => a.GetCatalogMapAsync(It.IsAny<ProductFilterRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("offline")).ReturnsAsync(new CatalogMapResponse());
        var page = Render<Map>();
        page.Find(".map-results [role='alert']").TextContent.Should().Contain("Nie udało się pobrać ofert");
        page.Markup.Should().NotContain("Brak pasujących wypożyczalni");
        page.Find(".map-results .map-link").Click();
        page.Find(".map-total").TextContent.Should().Contain("Brak pasujących wypożyczalni");
    }
}
