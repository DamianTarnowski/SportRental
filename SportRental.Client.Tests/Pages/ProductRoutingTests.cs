using Blazored.LocalStorage;
using Bunit;
using AwesomeAssertions;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using MudBlazor;
using MudBlazor.Services;
using System.Net.Http.Json;
using SportRental.Client.Pages;
using SportRental.Client.Services;
using SportRental.Shared.Models;
using SportRental.Shared.Services;
using SportRental.Shared.Time;

namespace SportRental.Client.Tests.Pages;

public sealed class ProductRoutingTests : AsyncBunitContext
{
    private readonly Mock<IApiService> _apiService = new();
    private readonly Mock<ICartService> _cartService = new();
    private readonly Mock<ILocalStorageService> _localStorage = new();
    private readonly Mock<ISnackbar> _snackbar = new();
    private readonly TenantListHandler _tenantListHandler = new();
    private readonly BookingClock _clock = new();
    private readonly SportRental.Shared.Models.Cart _cart = new();

    public ProductRoutingTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddMudServices();
        Services.AddSingleton<TimeProvider>(_clock);
        _snackbar.SetupGet(s => s.Configuration).Returns(new SnackbarConfiguration());
        Services.AddSingleton(_snackbar.Object);
        Services.AddSingleton(_apiService.Object);
        Services.AddSingleton(_cartService.Object);
        Services.AddSingleton(new TenantService(
            new HttpClient(_tenantListHandler) { BaseAddress = new Uri("http://localhost") },
            _localStorage.Object));

        _apiService
            .Setup(x => x.GetProductsPagedAsync(It.IsAny<ProductFilterRequest>()))
            .ReturnsAsync((ProductFilterRequest filter) => new ProductsPagedResponse
            {
                Page = filter.Page,
                PageSize = filter.PageSize,
                TotalPages = 1
            });
        _apiService
            .Setup(x => x.GetProductCatalogFacetsAsync())
            .ReturnsAsync(new ProductCatalogFacetsDto());
        _cartService.Setup(service => service.GetCart()).Returns(_cart);
        SetRendererInfo(new RendererInfo("Server", true));
    }

    [Fact]
    public async Task PhoneGetsItsLayoutFromTheFirstPictureAndTheNextPageKnowsTheScreen()
    {
        Services.GetRequiredService<ScreenHint>().Phone = true;
        var page = Render<Products>();
        page.FindAll(".products-mobile-filter-btn").Should().ContainSingle();

        await page.InvokeAsync(() => page.Instance.OnScreenResize(false));

        page.FindAll(".products-mobile-filter-btn").Should().BeEmpty("okno poszerzono");
        Services.GetRequiredService<ScreenHint>().Phone.Should().BeFalse("następna strona zacznie od tego układu");
    }

    [Fact]
    public async Task PeriodSummary_ShowsTheCheapestBookableTotalOnBothLayouts()
    {
        var pickup = PolishRentalTime.TodayLocal.AddDays(5).AddHours(9);
        Services.GetRequiredService<NavigationManager>().NavigateTo(
            $"products?pickup={RentalPeriod.Format(pickup)}&returnAt={RentalPeriod.Format(pickup.AddDays(1).AddHours(2))}");
        static ProductDto Bike(string name, decimal daily, decimal? amount) => new()
        {
            Id = Guid.NewGuid(), Category = "Rowery", Name = name, DailyPrice = daily,
            PeriodPrice = amount, AvailableQuantity = amount is null ? 0 : 1, IsAvailable = amount.HasValue
        };
        _apiService.Setup(a => a.GetProductsPagedAsync(It.IsAny<ProductFilterRequest>()))
            .ReturnsAsync(new ProductsPagedResponse
            {
                TotalCount = 3, AvailableCount = 2, Page = 1, TotalPages = 1, MinimumPrice = 10m,
                Items = [Bike("Zajęty", 10m, null), Bike("Drogi weekend", 50m, 180m), Bike("Promocja", 60m, 99.50m)]
            });
        var page = Render<Products>();
        page.Find(".catalog-best-price").TextContent.Should().Be("od 99,50 zł za termin");
        await page.InvokeAsync(() => page.Instance.OnScreenResize(true));
        page.Find(".products-mobile-stats").TextContent.Should().Contain("od 99,50 zł za termin").And.NotContain("10 zł");
        page.FindAll(".product-mobile-card-category").Should().OnlyContain(label => label.TextContent == "Rower");
        page.FindAll(".product-mobile-card-actions").Should().OnlyContain(buttons => buttons.TextContent.Contains("Do koszyka"));
        _apiService.Verify(a => a.GetProductsPagedAsync(It.IsAny<ProductFilterRequest>()), Times.Once);
    }

    [Fact]
    public async Task PeriodSummary_MorePagesRequireSortingBeforeClaimingTheMinimum()
    {
        var pickup = PolishRentalTime.TodayLocal.AddDays(9).AddHours(9);
        var nav = Services.GetRequiredService<NavigationManager>();
        nav.NavigateTo($"products?page=2&search=narty&pickup={RentalPeriod.Format(pickup)}&returnAt={RentalPeriod.Format(pickup.AddHours(6))}");
        _apiService.Setup(a => a.GetProductsPagedAsync(It.IsAny<ProductFilterRequest>()))
            .ReturnsAsync((ProductFilterRequest f) => new ProductsPagedResponse
            {
                TotalCount = 13, AvailableCount = 13, Page = f.Page, TotalPages = 2, MinimumPrice = 10m,
                Items = [new ProductDto
                {
                    Id = Guid.NewGuid(), Name = "Narty", DailyPrice = 10m, IsAvailable = true, AvailableQuantity = 4,
                    PeriodPrice = f.Sort == "period-asc" ? 22.50m : 150m
                }]
            });
        var page = Render<Products>();
        page.FindAll(".catalog-best-price").Should().BeEmpty();
        await page.Find("button.catalog-find-price").ClickAsync();
        page.WaitForAssertion(() => page.Find(".catalog-best-price").TextContent.Should().Be("od 22,50 zł za termin"));
        nav.Uri.Should().Contain("search=narty").And.Contain("sort=period-asc").And.Contain("pickup=").And.NotContain("page=2");
        _apiService.Verify(a => a.GetProductsPagedAsync(It.Is<ProductFilterRequest>(f =>
            f.Page == 1 && f.Sort == "period-asc" && f.Search == "narty")), Times.Once);
    }

    [Fact]
    public async Task LeavingTheList_DoesNotLoadTheMapsQueryInTheOutgoingComponent()
    {
        var nav = Services.GetRequiredService<NavigationManager>();
        nav.NavigateTo("products?search=rower");
        var page = Render<Products>();
        await page.InvokeAsync(() => nav.NavigateTo("map?search=deska"));
        _apiService.Verify(a => a.GetProductsPagedAsync(It.IsAny<ProductFilterRequest>()), Times.Once);
    }

    [Fact]
    public async Task ReopeningMobileFiltersDuringSearch_KeepsTheNewPanelOpen()
    {
        Services.GetRequiredService<NavigationManager>().NavigateTo("products");
        var pending = new TaskCompletionSource<ProductsPagedResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        _apiService.Setup(a => a.GetProductsPagedAsync(It.Is<ProductFilterRequest>(f => f.Search == "Deska")))
            .Returns(pending.Task);
        var page = Render<Products>();
        await page.InvokeAsync(() => page.Instance.OnScreenResize(true));
        page.Find(".products-mobile-filter-btn").Click();
        page.Find("input[placeholder='Nazwa sprzętu']").Input("Deska");
        var search = page.Find(".catalog-results-button").ClickAsync();
        page.WaitForAssertion(() => page.FindAll("#mobile-product-filters").Should().BeEmpty());
        page.Find(".products-mobile-filter-btn").Click();
        pending.SetResult(new ProductsPagedResponse { Page = 1, TotalPages = 1 });
        await search;
        page.Find(".products-mobile-filter-btn").GetAttribute("aria-expanded").Should().Be("true");
        page.Find("#mobile-product-filters").Should().NotBeNull();
        _apiService.Verify(a => a.GetProductsPagedAsync(It.Is<ProductFilterRequest>(f => f.Search == "Deska")), Times.Once);
    }

    [Fact]
    public void Products_AppliesSearchCategoryAndTenantIdFromRouteParameters()
    {
        var tenantId = Guid.NewGuid();
        var navigation = Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo(
            $"products?search=%20%20narty%20%20&category=%20%20Zimowe%20%20&tenantId=%20%20{tenantId:D}%20%20");

        Render<Products>();

        _apiService.Verify(x => x.GetProductsPagedAsync(
            It.Is<ProductFilterRequest>(filter =>
                filter.PageSize == 12 &&
                filter.Search == "narty" &&
                filter.Category == "Zimowe" &&
                filter.TenantId == tenantId &&
                filter.Tenant == null)), Times.Once);
    }

    [Fact]
    public async Task Products_DelayedCategoryResponseCannotReplaceNewerResultsOrLink()
    {
        var delayed = new TaskCompletionSource<ProductsPagedResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        _apiService.Setup(s => s.GetProductCatalogFacetsAsync())
            .ReturnsAsync(new ProductCatalogFacetsDto { Categories = ["Narty", "Rowery"] });
        _apiService.Setup(s => s.GetProductsPagedAsync(It.Is<ProductFilterRequest>(f => f.Category == "Narty")))
            .Returns(delayed.Task);
        _apiService.Setup(s => s.GetProductsPagedAsync(It.Is<ProductFilterRequest>(f => f.Category == "Rower")))
            .ReturnsAsync(new ProductsPagedResponse
            {
                Page = 1, TotalCount = 1, TotalPages = 1,
                Items = [new ProductDto { Id = Guid.NewGuid(), Name = "Rower górski", AvailableQuantity = 4 }]
            });
        var component = Render<Products>();
        var first = component.FindAll("button.filter-chip").Single(b => b.TextContent.Trim() == "Narty").ClickAsync();
        component.WaitForAssertion(() => _apiService.Verify(s =>
            s.GetProductsPagedAsync(It.Is<ProductFilterRequest>(f => f.Category == "Narty")), Times.Once));
        await component.FindAll("button.filter-chip").Single(b => b.TextContent.Trim() == "Rowery").ClickAsync();
        component.WaitForAssertion(() => component.Find(".product-card").TextContent.Should().Contain("Rower górski"));
        delayed.SetResult(new ProductsPagedResponse { Page = 1, TotalPages = 1, TotalCount = 0 });
        await first;
        component.Find(".product-card").TextContent.Should().Contain("Rower górski");
        component.Find(".product-card-title-link").GetAttribute("href").Should().EndWith("category=Rower");
        Services.GetRequiredService<NavigationManager>().Uri.Should().EndWith("products?category=Rower");
        _apiService.Verify(s => s.GetProductsPagedAsync(It.Is<ProductFilterRequest>(f => f.Category == "Rower")), Times.Once);
    }

    [Fact]
    public void Products_PrerenderedSnapshotMatchesSelectedPeriodAndPage()
    {
        SetRendererInfo(new RendererInfo("Static", false));
        var start = PolishRentalTime.TodayLocal.AddDays(3).AddHours(9);
        var uri = $"products?page=3&pickup={RentalPeriod.Format(start)}&returnAt={RentalPeriod.Format(start.AddDays(2))}";
        Services.GetRequiredService<NavigationManager>().NavigateTo(uri);
        var component = Render<Products>();
        component.Instance.InitialState.Should().NotBeNull();
        component.Instance.InitialState!.Path.Should().Be(uri.Replace(":", "%3A"));
    }

    [Fact]
    public void Products_RestoresDatesAndFiltersAndUsesSelectedWindowForQuickBooking()
    {
        var start = PolishRentalTime.TodayLocal.AddDays(4).AddHours(12);
        var end = start.AddDays(2);
        var navigation = Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo($"products?city=%C5%81%C3%B3d%C5%BA&page=2&sort=price-asc&minPrice=22.50&available=true&pickup={RentalPeriod.Format(start)}&returnAt={RentalPeriod.Format(end)}");
        var product = new ProductDto
        {
            Id = Guid.NewGuid(), TenantId = Guid.NewGuid(), Name = "Narty dla dwojga", City = "Łódź",
            DailyPrice = 50m, AvailableQuantity = 4, PeriodPrice = 112.49m
        };
        _apiService.Setup(s => s.GetProductsPagedAsync(It.IsAny<ProductFilterRequest>()))
            .ReturnsAsync(new ProductsPagedResponse { Items = [product], TotalCount = 13, AvailableCount = 13, Page = 2, TotalPages = 2 });
        var component = Render<Products>();
        component.Find(".product-card").TextContent.Should().Contain("112,49 zł").And.Contain("Wolne sztuki: 4");
        var link = component.Find(".product-card-title-link").GetAttribute("href");
        link.Should().StartWith($"products/{product.Id:D}?page=2&").And.Contain("pickup=").And.Contain("city=");
        _apiService.Verify(s => s.GetProductsPagedAsync(It.Is<ProductFilterRequest>(f =>
            f.Period != null && f.Period.PickupLocal == start && f.Period.ReturnLocal == end &&
            f.MinPrice == 22.50m && f.City == "Łódź" && f.Available == true && f.Page == 2 && f.Sort == "price-asc")), Times.Once);
        component.Find("button.product-add-btn").Click();
        _cartService.Verify(s => s.AddToCartAsync(product, 1, start, end), Times.Once);
    }

    [Fact]
    public void PeriodSortLink_PreservesDatesAndFallsBackToDailyPricesWhenCleared()
    {
        var navigation = Services.GetRequiredService<NavigationManager>();
        var pickup = PolishRentalTime.TodayLocal.AddDays(10).AddHours(9);
        var dropoff = pickup.AddDays(1).AddHours(2);
        navigation.NavigateTo($"products?sort=period-desc&pickup={RentalPeriod.Format(pickup)}&returnAt={RentalPeriod.Format(dropoff)}");
        var gear = new ProductDto
        {
            Id = Guid.NewGuid(), TenantId = Guid.NewGuid(), Name = "Deska szkoleniowa", DailyPrice = 120m,
            PeriodPrice = 188m, AvailableQuantity = 4
        };
        _apiService.Setup(s => s.GetProductsPagedAsync(It.IsAny<ProductFilterRequest>()))
            .ReturnsAsync(new ProductsPagedResponse { Page = 1, Items = [gear], TotalCount = 1 });
        var page = Render<Products>();
        page.WaitForElement(".product-card-title-link").GetAttribute("href").Should()
            .Contain("sort=period-desc").And.Contain("pickup=").And.Contain("returnAt=");
        _apiService.Verify(s => s.GetProductsPagedAsync(It.Is<ProductFilterRequest>(filter =>
            filter.Sort == "period-desc" && filter.Period != null)), Times.Once);

        page.Find(".clear-period").Click();
        page.WaitForAssertion(() => navigation.Uri.Should().EndWith("products?sort=price-desc"));
        page.Find(".product-card-title-link").GetAttribute("href").Should()
            .EndWith("sort=price-desc").And.NotContain("pickup=");
        _apiService.Verify(s => s.GetProductsPagedAsync(It.Is<ProductFilterRequest>(filter =>
            filter.Sort == "price-desc" && filter.Period == null)), Times.Once);
    }

    [Fact]
    public void Products_RejectsReversedDatesBeforeLoadingAndClearsPeriodWithoutLosingSearch()
    {
        var navigation = Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo("products?search=rower");
        var component = Render<Products>();
        var start = PolishRentalTime.TodayLocal.AddDays(4).AddHours(12);
        component.Find("[data-testid=catalog-pickup]").Change(RentalPeriod.Format(start));
        component.Find("[data-testid=catalog-return]").Change(RentalPeriod.Format(start.AddHours(-2)));
        component.Find("#period-form").Submit();
        component.Find(".period-error").TextContent.Should().Contain("po odbiorze");
        _apiService.Verify(s => s.GetProductsPagedAsync(It.IsAny<ProductFilterRequest>()), Times.Once);
        component.Find("[data-testid=catalog-return]").Change(RentalPeriod.Format(start.AddHours(2)));
        component.Find("#period-form").Submit();
        component.WaitForAssertion(() => navigation.Uri.Should().Contain("pickup=").And.Contain("search=rower"));
        component.Find(".clear-period").Click();
        component.WaitForAssertion(() => navigation.Uri.Should().EndWith("/products?search=rower"));
        _apiService.Verify(s => s.GetProductCatalogFacetsAsync(), Times.Once);
        _apiService.Verify(s => s.GetProductsPagedAsync(It.IsAny<ProductFilterRequest>()), Times.Exactly(3));
    }

    [Fact]
    public void Products_PreventsSilentSwitchToExistingCartDates()
    {
        var product = new ProductDto
        {
            Id = Guid.NewGuid(), TenantId = Guid.NewGuid(), Name = "Deska", DailyPrice = 50m, AvailableQuantity = 4
        };
        var start = PolishRentalTime.TodayLocal.AddDays(4).AddHours(12);
        _cart.AddItem(product, 1, start.AddDays(2), start.AddDays(3));
        Services.GetRequiredService<NavigationManager>().NavigateTo(
            $"products?pickup={RentalPeriod.Format(start)}&returnAt={RentalPeriod.Format(start.AddHours(5))}");
        _apiService.Setup(s => s.GetProductsPagedAsync(It.IsAny<ProductFilterRequest>()))
            .ReturnsAsync(new ProductsPagedResponse { Items = [product], TotalCount = 1, Page = 1, TotalPages = 1 });
        var component = Render<Products>();
        component.Find("button.product-add-btn").Click();
        component.WaitForElement(".catalog-cart-notice a").GetAttribute("href").Should().Be("cart");
        _cartService.Verify(s => s.AddToCartAsync(It.IsAny<ProductDto>(), It.IsAny<int>(),
            It.IsAny<DateTime?>(), It.IsAny<DateTime?>()), Times.Never);
    }

    [Fact]
    public void Products_DoesNotSilentlyRestrictMarketplaceToSavedTenant()
    {
        var tenantId = Guid.NewGuid();
        _localStorage
            .Setup(storage => storage.GetItemAsync<string>("selected_tenant_id", default))
            .ReturnsAsync(tenantId.ToString("D"));

        Render<Products>();

        _apiService.Verify(service => service.GetProductsPagedAsync(
            It.Is<ProductFilterRequest>(filter =>
                filter.PageSize == 12 && filter.TenantId == null)), Times.Once);
    }

    [Fact]
    public void Products_AddToCartUsesDaytimeWindow()
    {
        var product = new ProductDto
        {
            Id = Guid.NewGuid(),
            TenantId = Guid.NewGuid(),
            TenantName = "Rent Spot Kraków",
            Name = "Narty testowe",
            DailyPrice = 100m,
            IsAvailable = true,
            AvailableQuantity = 2
        };
        _apiService
            .Setup(service => service.GetProductsPagedAsync(It.IsAny<ProductFilterRequest>()))
            .ReturnsAsync((ProductFilterRequest filter) => new ProductsPagedResponse
            {
                Items = [product],
                TotalCount = 1,
                Page = filter.Page,
                PageSize = filter.PageSize,
                TotalPages = 1
            });

        DateTime? capturedStart = null;
        DateTime? capturedEnd = null;
        _cartService
            .Setup(service => service.AddToCartAsync(
                product, 1, It.IsAny<DateTime?>(), It.IsAny<DateTime?>()))
            .Callback<ProductDto, int, DateTime?, DateTime?>((_, _, start, end) =>
            {
                capturedStart = start;
                capturedEnd = end;
                _cart.AddItem(product, 1, start, end);
                _cart.Items.Single().HoldId = Guid.NewGuid();
            })
            .ReturnsAsync((CartUpdateResult)new CartUpdated());

        var component = Render<Products>();
        component.Find("button.product-add-btn").Click();

        capturedStart.Should().NotBeNull();
        capturedEnd.Should().NotBeNull();
        capturedStart!.Value.TimeOfDay.Should().Be(TimeSpan.FromHours(9));
        capturedEnd!.Value.TimeOfDay.Should().Be(TimeSpan.FromHours(17));
        capturedStart.Value.Date.Should().Be(PolishRentalTime.TodayLocal.AddDays(1));
        capturedEnd.Value.Date.Should().Be(PolishRentalTime.TodayLocal.AddDays(2));
    }

    [Fact]
    public void Products_ShowsPickupContextAndReportsHoldFailureWithoutFalseSuccess()
    {
        var product = new ProductDto
        {
            Id = Guid.NewGuid(),
            TenantId = Guid.NewGuid(),
            TenantName = "Rent Spot Kraków",
            City = "Kraków",
            Name = "Rower testowy",
            DailyPrice = 80m,
            IsAvailable = true,
            AvailableQuantity = 2
        };
        _apiService
            .Setup(service => service.GetProductsPagedAsync(It.IsAny<ProductFilterRequest>()))
            .ReturnsAsync((ProductFilterRequest filter) => new ProductsPagedResponse
            {
                Items = [product],
                TotalCount = 1,
                Page = filter.Page,
                PageSize = filter.PageSize,
                TotalPages = 1
            });
        _cartService
            .Setup(service => service.AddToCartAsync(
                product, 1, It.IsAny<DateTime?>(), It.IsAny<DateTime?>()))
            .Callback<ProductDto, int, DateTime?, DateTime?>((_, _, start, end) =>
                _cart.AddItem(product, 1, start, end))
            .ReturnsAsync((CartUpdateResult)new CartLineWithoutHold("Wypożyczalnia jest zamknięta w wybranym terminie."));

        var component = Render<Products>();

        component.WaitForAssertion(() =>
        {
            var card = component.Find(".product-card");
            card.TextContent.Should().Contain("Rent Spot Kraków");
            card.TextContent.Should().Contain("Odbiór: Kraków");
        });
        component.Find("button.product-add-btn").Click();

        component.WaitForAssertion(() =>
        {
            var snackbarCalls = _snackbar.Invocations
                .Where(invocation => invocation.Method.Name == nameof(ISnackbar.Add))
                .ToList();
            snackbarCalls.Should().Contain(invocation =>
                invocation.Arguments.Count > 0 &&
                invocation.Arguments[0] != null &&
                invocation.Arguments[0]!.ToString()!.Contains(
                    "Wypożyczalnia jest zamknięta",
                    StringComparison.Ordinal));
            snackbarCalls.Should().NotContain(invocation =>
                invocation.Arguments.OfType<Severity>().Contains(Severity.Success));
        });
    }

    [Fact]
    public void Products_MobileMakesExplicitTenantVisibleAndKeepsTenantSwitcherAvailable()
    {
        var selectedTenantId = Guid.NewGuid();
        var otherTenantId = Guid.NewGuid();
        Services.GetRequiredService<NavigationManager>()
            .NavigateTo($"products?tenantId={selectedTenantId:D}");

        var selectedProduct = new ProductDto
        {
            Id = Guid.NewGuid(),
            TenantId = selectedTenantId,
            TenantName = "Alpine Rent",
            Name = "Narty",
            Category = "Zimowe",
            DailyPrice = 100m,
            IsAvailable = true,
            AvailableQuantity = 2
        };
        var otherProduct = new ProductDto
        {
            Id = Guid.NewGuid(),
            TenantId = otherTenantId,
            TenantName = "Rowerownia",
            Name = "Rower",
            Category = "Rowery",
            DailyPrice = 80m,
            IsAvailable = true,
            AvailableQuantity = 1
        };
        _apiService
            .Setup(service => service.GetProductsPagedAsync(It.IsAny<ProductFilterRequest>()))
            .ReturnsAsync((ProductFilterRequest filter) => new ProductsPagedResponse
            {
                Items = [selectedProduct],
                TotalCount = 1,
                Page = filter.Page,
                PageSize = filter.PageSize,
                TotalPages = 1
            });
        _apiService
            .Setup(service => service.GetProductCatalogFacetsAsync())
            .ReturnsAsync(new ProductCatalogFacetsDto
            {
                Tenants =
                [
                    new ProductCatalogTenantFacetDto { TenantId = selectedTenantId, Name = selectedProduct.TenantName! },
                    new ProductCatalogTenantFacetDto { TenantId = otherTenantId, Name = otherProduct.TenantName! }
                ],
                TotalCount = 2,
                AvailableCount = 2,
                MinimumPrice = 80m,
                MaximumPrice = 100m,
                AveragePrice = 90m
            });

        var component = Render<Products>();
        component.InvokeAsync(() => component.Instance.OnScreenResize(true));

        component.WaitForAssertion(() =>
        {
            component.Find(".products-mobile-tenant-context").TextContent
                .Should().Contain("Alpine Rent");
            component.Find(".products-mobile-filter-btn").GetAttribute("aria-expanded")
                .Should().Be("false");
            var card = component.Find(".product-mobile-card");
            card.GetAttribute("role").Should().BeNull();
            card.GetAttribute("tabindex").Should().BeNull();
            card.QuerySelector("button.product-mobile-details-btn")
                .Should().NotBeNull();
            card.QuerySelector("button.product-mobile-cart-btn")
                .Should().NotBeNull();
            card.QuerySelector(".product-mobile-card-actions")
                .Should().NotBeNull();
            card.QuerySelector(".product-mobile-actions")
                .Should().BeNull("karta katalogu nie może odziedziczyć stałego paska akcji widoku szczegółów");
        });

        component.Find(".products-mobile-tenant-context button").Click();
        component.WaitForAssertion(() =>
        {
            component.Find("#mobile-product-filters").Should().NotBeNull();
            component.Find(".products-mobile-filter-btn").GetAttribute("aria-expanded")
                .Should().Be("true");
            component.Find("button.filter-chip-mobile").HasAttribute("aria-pressed").Should().BeTrue();
        });
        _apiService.Verify(service => service.GetProductCatalogFacetsAsync(), Times.Once);
    }

    [Fact]
    public void Products_LoadsMarketplaceFilterOptionsFromCompactFacetsEndpoint()
    {
        var firstTenantId = Guid.NewGuid();
        var secondTenantId = Guid.NewGuid();
        var firstProduct = new ProductDto
        {
            Id = Guid.NewGuid(),
            TenantId = firstTenantId,
            TenantName = "Tenant z pierwszej strony",
            Name = "Narty",
            DailyPrice = 100m,
            IsAvailable = true,
            AvailableQuantity = 1
        };
        var secondProduct = new ProductDto
        {
            Id = Guid.NewGuid(),
            TenantId = secondTenantId,
            TenantName = "Tenant z drugiej strony",
            Name = "Rower",
            DailyPrice = 80m,
            IsAvailable = true,
            AvailableQuantity = 1
        };

        _apiService
            .Setup(service => service.GetProductCatalogFacetsAsync())
            .ReturnsAsync(new ProductCatalogFacetsDto
            {
                Tenants =
                [
                    new ProductCatalogTenantFacetDto { TenantId = firstTenantId, Name = firstProduct.TenantName! },
                    new ProductCatalogTenantFacetDto { TenantId = secondTenantId, Name = secondProduct.TenantName! }
                ],
                TotalCount = 101,
                AvailableCount = 77,
                MinimumPrice = 80m,
                MaximumPrice = 100m,
                AveragePrice = 90m
            });
        _apiService
            .Setup(service => service.GetProductsPagedAsync(It.IsAny<ProductFilterRequest>()))
            .ReturnsAsync((ProductFilterRequest filter) => new ProductsPagedResponse
            {
                Items = [firstProduct],
                TotalCount = 101,
                AvailableCount = 77,
                AveragePrice = 90m,
                MinimumPrice = 80m,
                Page = filter.Page,
                PageSize = filter.PageSize,
                TotalPages = 9
            });

        var component = Render<Products>();

        component.WaitForAssertion(() =>
        {
            var stats = component.FindAll(".products-stat-value");
            stats.Should().HaveCountGreaterThanOrEqualTo(2);
            stats[0].TextContent.Trim().Should().Be("101");
            stats[1].TextContent.Trim().Should().Be("77");
        });
        _apiService.Verify(service => service.GetProductCatalogFacetsAsync(), Times.Once);
        _apiService.Verify(service => service.GetProductsPagedAsync(
            It.Is<ProductFilterRequest>(filter => filter.PageSize == 100)), Times.Never);
    }

    [Fact]
    public void Products_AlwaysShowsPickupContextAndUsesSeparateCardActions()
    {
        var withAddress = new ProductDto
        {
            Id = Guid.NewGuid(),
            TenantId = Guid.NewGuid(),
            TenantName = "Alpine Rent",
            Name = "Narty",
            PickupAddress = "ul. Górska 1",
            ImageUrl = "https://cdn.example.test/narty/w800.jpg",
            ImageVariantWidths = [400, 800, 1280],
            HasOriginalImage = true,
            DailyPrice = 100m,
            IsAvailable = true,
            AvailableQuantity = 2
        };
        var withoutLocation = new ProductDto
        {
            Id = Guid.NewGuid(),
            TenantId = Guid.NewGuid(),
            TenantName = "Rowerownia",
            Name = "Rower",
            DailyPrice = 80m,
            IsAvailable = true,
            AvailableQuantity = 1
        };
        _apiService
            .Setup(service => service.GetProductsPagedAsync(It.IsAny<ProductFilterRequest>()))
            .ReturnsAsync((ProductFilterRequest filter) => new ProductsPagedResponse
            {
                Items = [withAddress, withoutLocation],
                TotalCount = 2,
                Page = filter.Page,
                PageSize = filter.PageSize,
                TotalPages = 1
            });

        var component = Render<Products>();

        component.WaitForAssertion(() =>
        {
            var cards = component.FindAll(".product-card");
            cards.Should().HaveCount(2);
            cards[0].TextContent.Should().Contain("Odbiór: ul. Górska 1");
            cards[1].TextContent.Should().Contain("Odbiór: Adres odbioru do potwierdzenia");
            cards.Should().OnlyContain(card =>
                card.GetAttribute("role") == null &&
                card.GetAttribute("tabindex") == null &&
                card.QuerySelector("button.product-quick-btn-secondary") != null &&
                card.QuerySelector("button.product-add-btn") != null);

            var image = cards[0].QuerySelector("img")!;
            image.GetAttribute("src").Should().EndWith("/w400.jpg");
            image.GetAttribute("data-fallback-src").Should().Be(withAddress.ImageUrl);
        });

        component.InvokeAsync(() => component.Instance.OnScreenResize(true));
        component.WaitForAssertion(() =>
        {
            var cards = component.FindAll(".product-mobile-card");
            cards.Should().HaveCount(2);
            cards[0].TextContent.Should().Contain("Odbiór: ul. Górska 1");
            cards[1].TextContent.Should().Contain("Odbiór: Adres odbioru do potwierdzenia");
            cards.Should().OnlyContain(card =>
                card.GetAttribute("role") == null &&
                card.GetAttribute("tabindex") == null &&
                card.QuerySelector(".product-mobile-card-actions") != null &&
                card.QuerySelector(".product-mobile-actions") == null &&
                card.QuerySelector("button.product-mobile-details-btn") != null &&
                card.QuerySelector("button.product-mobile-cart-btn") != null);
        });
    }

    [Fact]
    public void Details_WithoutAChosenTermStartsWhenTheShopIsOpen()
    {
        var pickup = PolishRentalTime.TodayLocal.AddDays(3).AddHours(10);
        var open = RentalPeriod.FromLocal(pickup, pickup.AddHours(6)) is RentalPeriod period ? period : throw new InvalidOperationException();
        var product = new ProductDto
        {
            Id = Guid.NewGuid(), TenantId = Guid.NewGuid(), Name = "Narty zjazdowe", DailyPrice = 70m, PeriodPrice = 70m, AvailableQuantity = 2
        };
        Services.GetRequiredService<NavigationManager>().NavigateTo($"products/{product.Id:D}");
        _apiService.Setup(s => s.GetFirstPeriodAsync(product.Id, It.IsAny<CancellationToken>())).ReturnsAsync(open);
        _apiService.Setup(s => s.GetProductForPeriodAsync(product.Id, open, RentalTypeDto.Daily, It.IsAny<CancellationToken>())).ReturnsAsync(product);

        var component = Render<ProductDetails>(p => p.Add(c => c.Id, product.Id));

        component.Find("[data-testid=product-pickup]").GetAttribute("value").Should().Be(RentalPeriod.Format(pickup));
        component.Find("[data-testid=product-return]").GetAttribute("value").Should().Be(RentalPeriod.Format(pickup.AddHours(6)));
        component.Find(".product-details-add-btn").HasAttribute("disabled").Should().BeFalse();
    }

    [Fact]
    public void Details_UsesPeriodFromListAndRepricesWhenHourlyDurationChanges()
    {
        var navigation = Services.GetRequiredService<NavigationManager>();
        var pickup = PolishRentalTime.TodayLocal.AddDays(6).AddHours(9);
        var product = new ProductDto
        {
            Id = Guid.NewGuid(), TenantId = Guid.NewGuid(), Name = "Deska szkoleniowa", DailyPrice = 120m,
            HourlyPrice = 25.25m, PeriodPrice = 299.50m, AvailableQuantity = 4
        };
        var query = $"page=2&category=SUP&pickup={RentalPeriod.Format(pickup)}&returnAt={RentalPeriod.Format(pickup.AddDays(2))}";
        navigation.NavigateTo($"products/{product.Id:D}?{query}");
        _apiService.Setup(s => s.GetProductForPeriodAsync(product.Id, It.IsAny<RentalPeriod>(), It.IsAny<RentalTypeDto>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(product);
        var component = Render<ProductDetails>(p => p.Add(c => c.Id, product.Id));
        component.Find("[data-testid=product-period-price]").TextContent.Should().Contain("299,50 zł");
        component.Find("[data-testid=catalog-back]").GetAttribute("href").Should().Be($"products?{query.Replace(":", "%3A")}");
        component.Find("[data-testid=product-tariff]").Change("1");
        component.Find(".booking-warning").TextContent.Should().Contain("24 godziny");
        component.Find(".product-details-add-btn").HasAttribute("disabled").Should().BeTrue();
        component.Find("[data-testid=product-hours]").Change("3");
        component.WaitForAssertion(() =>
        {
            component.Find("[data-testid=product-return]").HasAttribute("readonly").Should().BeTrue();
            component.Find("[data-testid=product-period-price]").TextContent.Should().Contain("75,75 zł");
        });
        _apiService.Verify(s => s.GetProductForPeriodAsync(product.Id,
            It.Is<RentalPeriod>(p => p.PickupLocal == pickup && p.ReturnLocal == pickup.AddHours(3)),
            RentalTypeDto.Hourly, It.IsAny<CancellationToken>()), Times.Once);
        component.Find("[data-testid=product-hours]").Change("25");
        component.Find("button.product-details-add-btn").HasAttribute("disabled").Should().BeTrue();
        component.Find(".booking-warning").TextContent.Should().Contain("24 godzin");

        component.Find("[data-testid=product-tariff]").Change("0");
        var end = pickup.AddMinutes(150);
        component.Find("[data-testid=product-return]").Change(RentalPeriod.Format(end));
        component.Find("[data-testid=product-tariff]").Change("1");
        component.WaitForAssertion(() =>
        {
            component.Find("[data-testid=product-hours]").GetAttribute("value").Should().Be("3");
            component.Find("[data-testid=product-return]").GetAttribute("value").Should().Be(RentalPeriod.Format(end));
            component.Find("[data-testid=product-period-price]").TextContent.Should()
                .Contain("2 godz. 30 min · opłata za 3 godz.").And.Contain("75,75 zł");
        });
        component.Find("[data-testid=product-pickup]").Change(RentalPeriod.Format(pickup.AddHours(1)));
        component.Find("[data-testid=product-return]").GetAttribute("value").Should().Be(RentalPeriod.Format(end.AddHours(1)));
        component.Find("[data-testid=product-full-hours]").Click();
        component.Find("[data-testid=product-return]").GetAttribute("value").Should().Be(RentalPeriod.Format(pickup.AddHours(4)));
        component.FindAll("[data-testid=product-full-hours]").Should().BeEmpty();
        component.Find("[data-testid=product-period-price]").TextContent.Should().Contain("75,75 zł");
        _cart.Items.Should().BeEmpty();
    }

    [Fact]
    public async Task Details_AlternativesFollowTheSelectedHoursOnBothLayoutsAndDoNotLoadTheFirstPage()
    {
        var pickup = PolishRentalTime.TodayLocal.AddDays(8).AddHours(9);
        var product = Guid.NewGuid();
        var shop = Guid.NewGuid();
        var alternative = Guid.NewGuid();
        var urls = Services.GetRequiredService<NavigationManager>();
        urls.NavigateTo($"products/{product}?category=Rowery&pickup={RentalPeriod.Format(pickup)}&returnAt={RentalPeriod.Format(pickup.AddHours(3))}&tariff=hourly");
        _apiService.Setup(s => s.GetTenantLocationsAsync(shop)).ReturnsAsync([]);
        _apiService.Setup(s => s.GetProductForPeriodAsync(
                product, It.IsAny<RentalPeriod>(), RentalTypeDto.Hourly, It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid _, RentalPeriod p, RentalTypeDto _, CancellationToken _) => new ProductDto
            {
                Id = product, TenantId = shop, Name = "Rower miejski", DailyPrice = 120m, HourlyPrice = 20m,
                IsAvailable = false, AvailableQuantity = 0, AvailabilityMessage = "Brak wolnych sztuk.",
                Alternatives = [new()
                {
                    Id = alternative, TenantId = shop, TenantName = "Miejski Sport", Name = "Trekking",
                    Category = "Rowery", HourlyPrice = 18m, DailyPrice = 99m, PeriodPrice = p.Hours * 18m, AvailableQuantity = 1
                }]
            });

        var page = Render<ProductDetails>(p => p.Add(c => c.Id, product));
        page.WaitForAssertion(() =>
        {
            page.Find("button.product-details-add-btn").HasAttribute("disabled").Should().BeTrue();
            page.Find("[data-testid=product-hours]").GetAttribute("value").Should().Be("3");
            var link = page.Find("a.related-product-card");
            link.TextContent.Should().Contain("54,00 zł").And.Contain("za 3 godz.").And.NotContain("99,00 zł");
            link.GetAttribute("href").Should().Be($"products/{alternative}?category=Rower&pickup={pickup:yyyy-MM-dd}T09%3A00&returnAt={pickup:yyyy-MM-dd}T12%3A00&tariff=hourly");
        });

        await page.InvokeAsync(() => page.Instance.OnScreenResize(true));
        page.WaitForElement(".product-mobile a.related-product-card");
        page.Find("[data-testid=product-hours]").Change("4");
        page.WaitForAssertion(() =>
        {
            var link = page.Find(".product-mobile a.related-product-card");
            link.TextContent.Should().Contain("72,00 zł").And.Contain("za 4 godz.");
            link.GetAttribute("href").Should().EndWith($"returnAt={pickup:yyyy-MM-dd}T13%3A00&tariff=hourly");
        });
        page.Find("[data-testid=product-hours]").Change("25");
        page.FindAll(".related-product-card").Should().BeEmpty();
        _apiService.Verify(s => s.GetTenantLocationsAsync(shop), Times.Once);
        _apiService.Verify(s => s.GetProductsAsync(It.IsAny<int>(), It.IsAny<int>()), Times.Never);
    }

    [Fact]
    public void Details_DailyOnlyEquipmentStillOffersHourlyAlternativesForTheCartWindow()
    {
        var pickup = PolishRentalTime.TodayLocal.AddDays(9).AddHours(9);
        var tenant = Guid.NewGuid();
        var id = Guid.NewGuid();
        _cart.Items.Add(new CartItem
        {
            ProductId = Guid.NewGuid(), ProductName = "Rower", TenantId = tenant, HourlyPrice = 20m,
            StartDate = pickup, EndDate = pickup.AddHours(3), RentalType = RentalTypeDto.Hourly, HoursRented = 3
        });
        var nav = Services.GetRequiredService<NavigationManager>();
        nav.NavigateTo($"products/{id}?pickup={RentalPeriod.Format(pickup)}&returnAt={RentalPeriod.Format(pickup.AddHours(3))}&tariff=hourly");
        _apiService.Setup(s => s.GetProductForPeriodAsync(
                id, It.IsAny<RentalPeriod>(), RentalTypeDto.Hourly, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProductDto
            {
                Id = id, TenantId = tenant, Name = "Miejski", DailyPrice = 80m, IsAvailable = false,
                AvailabilityMessage = "Ten sprzęt można wypożyczyć tylko na dni.",
                Alternatives = [new()
                {
                    Id = Guid.NewGuid(), TenantId = tenant, Name = "Trekking", AvailableQuantity = 2,
                    HourlyPrice = 15m, PeriodPrice = 45m
                }]
            });

        var page = Render<ProductDetails>(p => p.Add(c => c.Id, id));
        page.WaitForAssertion(() =>
        {
            page.Find("[data-testid=booking-cart-terms] a").GetAttribute("href").Should().Be("cart");
            page.Find("[data-testid=product-tariff]").HasAttribute("disabled").Should().BeTrue();
            page.Find(".booking-warning").TextContent.Should().Contain("tylko na dni");
            page.Find(".product-details-add-btn").HasAttribute("disabled").Should().BeTrue();
            page.Find("a.related-product-card").TextContent.Should().Contain("Trekking").And.Contain("45,00 zł");
        });
        _apiService.Verify(s => s.GetProductForPeriodAsync(
            id, It.IsAny<RentalPeriod>(), RentalTypeDto.Hourly, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Details_OffersTheLowerPriceWithoutChangingTheWindowOrTheCustomersCart()
    {
        var pickup = PolishRentalTime.TodayLocal.AddDays(10).AddHours(9);
        var id = Guid.NewGuid();
        var tenant = Guid.NewGuid();
        var nav = Services.GetRequiredService<NavigationManager>();
        nav.NavigateTo($"products/{id}?pickup={RentalPeriod.Format(pickup)}&returnAt={RentalPeriod.Format(pickup.AddHours(3))}");
        _apiService.Setup(s => s.GetProductForPeriodAsync(
                id, It.IsAny<RentalPeriod>(), It.IsAny<RentalTypeDto>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid _, RentalPeriod p, RentalTypeDto tariff, CancellationToken _) => new ProductDto
            {
                Id = id, TenantId = tenant, Name = "Narty", DailyPrice = 80m, HourlyPrice = 40m,
                IsAvailable = true, AvailableQuantity = 2,
                PeriodPrice = tariff == RentalTypeDto.Hourly ? 40m * p.Hours : 150m,
                CheaperRate = tariff == RentalTypeDto.Hourly ? null : new(RentalTypeDto.Hourly, 120m, 30m)
            });
        var page = Render<ProductDetails>(p => p.Add(c => c.Id, id));
        page.WaitForAssertion(() =>
        {
            page.Find("[data-testid=product-saving]").TextContent.Should().Contain("o 30,00 zł taniej");
            page.Find("[data-testid=product-period-price]").TextContent.Should().Contain("150,00 zł");
        });
        await page.Find("[data-testid=product-saving] button").ClickAsync();

        page.Find("[data-testid=product-hours]").GetAttribute("value").Should().Be("3");
        page.Find("[data-testid=product-pickup]").GetAttribute("value").Should().Be(RentalPeriod.Format(pickup));
        page.Find("[data-testid=product-return]").GetAttribute("value").Should().Be(RentalPeriod.Format(pickup.AddHours(3)));
        page.Find("[data-testid=product-period-price]").TextContent.Should().Contain("120,00 zł");
        page.FindAll("[data-testid=product-saving]").Should().BeEmpty();
        _cart.Items.Should().BeEmpty();
        _apiService.Verify(s => s.GetProductForPeriodAsync(id,
            It.Is<RentalPeriod>(p => p.PickupLocal == pickup && p.ReturnLocal == pickup.AddHours(3)),
            RentalTypeDto.Hourly, It.IsAny<CancellationToken>()), Times.Once);

        _cart.Items.Add(new CartItem
        {
            TenantId = tenant, ProductId = Guid.NewGuid(), ProductName = "Kask",
            StartDate = pickup, EndDate = pickup.AddHours(3), RentalType = RentalTypeDto.Daily
        });
        var locked = page;
        locked.Render(p => p.Add(c => c.Id, id));
        locked.WaitForElement("[data-testid=booking-cart-terms]");
        locked.FindAll("[data-testid=product-saving]").Should().BeEmpty();
        locked.Find("[data-testid=product-tariff]").HasAttribute("disabled").Should().BeTrue();
    }

    [Fact]
    public async Task YourLastUnitInTheCart_IsNotShownAsALostReservationOnDesktopOrMobile()
    {
        var pickup = PolishRentalTime.TodayLocal.AddDays(6).AddHours(9);
        var item = new CartItem
        {
            ProductId = Guid.NewGuid(), ProductName = "Narty", TenantId = Guid.NewGuid(), Quantity = 1,
            StartDate = pickup, EndDate = pickup.AddHours(3), HoldId = Guid.NewGuid(),
            HoldExpiresAtUtc = DateTime.UtcNow.AddMinutes(10)
        };
        _cart.Items.Add(item);
        Services.GetRequiredService<NavigationManager>().NavigateTo(
            $"products/{item.ProductId}?pickup={RentalPeriod.Format(pickup)}&returnAt={RentalPeriod.Format(item.EndDate)}");
        var offer = new ProductDto
        {
            Id = item.ProductId, TenantId = item.TenantId, Name = item.ProductName, DailyPrice = 115m,
            IsAvailable = false, FullyBooked = true, AvailableQuantity = 0,
            AvailabilityMessage = "Brak wolnych sztuk w tym terminie."
        };
        _apiService.Setup(s => s.GetProductForPeriodAsync(
                offer.Id, It.IsAny<RentalPeriod>(), RentalTypeDto.Daily, It.IsAny<CancellationToken>()))
            .ReturnsAsync(offer);

        var page = Render<ProductDetails>(p => p.Add(c => c.Id, item.ProductId));
        foreach (var mobile in new[] { false, true })
        {
            await page.InvokeAsync(() => page.Instance.OnScreenResize(mobile));
            page.WaitForElement("[data-testid=product-reserved]").TextContent.Should().Contain("1 szt.");
            page.FindAll(".booking-warning").Should().BeEmpty();
            var add = page.Find(mobile ? ".product-mobile-add" : ".product-details-add-btn");
            add.HasAttribute("disabled").Should().BeTrue();
            add.TextContent.Should().Contain("W koszyku");
            page.Find(mobile ? ".product-mobile-cart-cta" : ".product-details-cart-link")
                .GetAttribute("href").Should().Be("cart");
        }

        item.HoldExpiresAtUtc = DateTime.UtcNow.AddSeconds(-1);
        await page.InvokeAsync(() => page.Instance.OnScreenResize(false));
        page.WaitForElement(".booking-warning").TextContent.Should().Contain("Brak wolnych sztuk");
        page.FindAll("[data-testid=product-reserved]").Should().BeEmpty();
    }

    [Fact]
    public void YourExistingHoldDoesNotHideAChangeInShopOpeningHours()
    {
        var pickup = PolishRentalTime.TodayLocal.AddDays(9).AddHours(10);
        var item = new CartItem
        {
            ProductId = Guid.NewGuid(), ProductName = "Narty", TenantId = Guid.NewGuid(),
            StartDate = pickup, EndDate = pickup.AddHours(3), HoldId = Guid.NewGuid(),
            HoldExpiresAtUtc = DateTime.UtcNow.AddMinutes(10)
        };
        _cart.Items.Add(item);
        Services.GetRequiredService<NavigationManager>().NavigateTo(
            $"products/{item.ProductId}?pickup={RentalPeriod.Format(pickup)}&returnAt={RentalPeriod.Format(item.EndDate)}");
        _apiService.Setup(s => s.GetProductForPeriodAsync(
                item.ProductId, It.IsAny<RentalPeriod>(), RentalTypeDto.Daily, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProductDto
            {
                Id = item.ProductId, TenantId = item.TenantId, Name = "Narty", IsAvailable = false,
                AvailabilityMessage = "Wypożyczalnia jest zamknięta w godzinie odbioru."
            });
        var page = Render<ProductDetails>(p => p.Add(c => c.Id, item.ProductId));
        page.WaitForElement(".booking-warning").TextContent.Should().Contain("zamknięta");
        page.Find(".product-details-add-btn").HasAttribute("disabled").Should().BeTrue();
    }

    private sealed class BookingClock : TimeProvider
    {
        private DateTimeOffset? _now;
        public override DateTimeOffset GetUtcNow() => _now ?? DateTimeOffset.UtcNow;
        public void SetUtcNow(DateTime now) => _now = now;
        public Alarm? Pending { get; private set; }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            // Keep component library polling on its normal clock. Only the reservation delay is one-shot.
            if (!_now.HasValue || period != Timeout.InfiniteTimeSpan)
                return base.CreateTimer(callback, state, dueTime, period);
            return Pending = new Alarm(dueTime, () =>
            {
                _now += dueTime;
                callback(state);
            });
        }

        public sealed class Alarm(TimeSpan delay, Action fire) : ITimer
        {
            public TimeSpan Delay { get; } = delay;
            public bool Stopped { get; private set; }
            public bool Change(TimeSpan dueTime, TimeSpan period) => throw new NotSupportedException();
            public void Fire()
            {
                Stopped.Should().BeFalse();
                fire();
            }
            public void Dispose() => Stopped = true;
            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    private CartItem SetUpReservedProduct(DateTime now)
    {
        var pickup = PolishRentalTime.FromUtc(now).Date.AddDays(4).AddHours(9);
        var item = new CartItem
        {
            ProductId = Guid.NewGuid(), ProductName = "Narty", TenantId = Guid.NewGuid(),
            StartDate = pickup, EndDate = pickup.AddHours(3), HoldId = Guid.NewGuid(),
            HoldExpiresAtUtc = now.AddMinutes(10)
        };
        _cart.Items.Add(item);
        Services.GetRequiredService<NavigationManager>().NavigateTo(
            $"products/{item.ProductId}?pickup={RentalPeriod.Format(pickup)}&returnAt={RentalPeriod.Format(item.EndDate)}");
        return item;
    }

    private static ProductDto Availability(CartItem item, int free) => new()
    {
        Id = item.ProductId, TenantId = item.TenantId, Name = item.ProductName, DailyPrice = 120m,
        IsAvailable = free > 0, FullyBooked = free == 0, AvailableQuantity = free,
        AvailabilityMessage = free > 0 ? null : "Brak wolnych sztuk w tym terminie."
    };

    [Fact]
    public async Task QuickAdd_WaitsForStorageAndCannotBookAChangedDateFromTheNextSearch()
    {
        var item = SetUpReservedProduct(DateTime.UtcNow);
        _cart.Items.Clear();
        var offer = Availability(item, 2);
        var opening = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var checking = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _cartService.SetupSequence(s => s.EnsureLoadedAsync())
            .Returns(opening.Task).Returns(checking.Task);
        _apiService.Setup(s => s.GetProductsPagedAsync(It.IsAny<ProductFilterRequest>()))
            .ReturnsAsync(new ProductsPagedResponse { Page = 1, Items = [offer], TotalCount = 1 });
        var page = Render<Products>();
        page.WaitForElement(".product-add-btn").HasAttribute("disabled").Should().BeTrue();
        opening.SetResult();
        page.WaitForAssertion(() => page.Find(".product-add-btn").HasAttribute("disabled").Should().BeFalse());

        var click = page.Find(".product-add-btn").ClickAsync();
        page.WaitForAssertion(() => _cartService.Verify(s => s.EnsureLoadedAsync(), Times.Exactly(2)));
        await page.Find(".clear-period").ClickAsync();
        page.WaitForAssertion(() => page.FindAll("[data-testid=catalog-current-period]").Should().BeEmpty());
        checking.SetResult();
        await click;

        _cartService.Verify(s => s.AddToCartAsync(It.IsAny<ProductDto>(), It.IsAny<int>(),
            It.IsAny<DateTime?>(), It.IsAny<DateTime?>()), Times.Never);
        page.FindAll(".catalog-cart-notice, .catalog-cart-confirmed").Should().BeEmpty();
        _cart.Items.Should().BeEmpty();
    }

    [Fact]
    public async Task OldListFinishingBeforeCartNotification_CannotConsumeItsStockChange()
    {
        var now = DateTime.UtcNow;
        _clock.SetUtcNow(now);
        var item = SetUpReservedProduct(now);
        _cart.Items.Clear();
        var initial = new ProductsPagedResponse
        {
            Page = 1, StockCheckedAtUtc = now, Items = [Availability(item, 1)], TotalCount = 1
        };
        var listing = new TaskCompletionSource<ProductsPagedResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var refresh = new TaskCompletionSource<ProductsPagedResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        _apiService.Setup(s => s.GetProductCatalogFacetsAsync())
            .ReturnsAsync(new ProductCatalogFacetsDto { Categories = ["Narty"] });
        _apiService.SetupSequence(s => s.GetProductsPagedAsync(It.IsAny<ProductFilterRequest>()))
            .ReturnsAsync(initial).Returns(listing.Task).Returns(refresh.Task);
        var page = Render<Products>();
        var choose = page.FindAll("button.filter-chip").Single(b => b.TextContent.Trim() == "Narty").ClickAsync();
        page.WaitForAssertion(() => _apiService.Verify(s => s.GetProductsPagedAsync(It.IsAny<ProductFilterRequest>()), Times.Exactly(2)));

        _cart.Items.Add(item);
        listing.SetResult(initial);
        await choose;
        await page.InvokeAsync(() => _cartService.Raise(s => s.CartChanged += null, EventArgs.Empty));
        page.WaitForAssertion(() => page.Find(".product-add-btn").HasAttribute("disabled").Should().BeTrue());
        _apiService.Verify(s => s.GetProductsPagedAsync(It.IsAny<ProductFilterRequest>()), Times.Exactly(3));

        refresh.SetResult(new ProductsPagedResponse
        {
            Page = 1, StockCheckedAtUtc = now, Items = [Availability(item, 0)], TotalCount = 1
        });
        page.WaitForAssertion(() =>
        {
            page.Find(".catalog-cart-link").TextContent.Should().Contain("W koszyku");
            page.Find(".catalog-stock-note").TextContent.Should().Contain("Brak dodatkowych sztuk");
            page.Find(".product-add-btn").HasAttribute("disabled").Should().BeTrue();
        });
    }

    [Fact]
    public async Task QuickAdd_UpdatesAvailableUnitsAndShowsTheLastReservedUnitUntilExpiry()
    {
        var now = DateTime.UtcNow;
        _clock.SetUtcNow(now);
        var item = SetUpReservedProduct(now);
        _cart.Items.Clear();
        var offer = Availability(item, 1);
        _apiService.Setup(s => s.GetProductsPagedAsync(It.IsAny<ProductFilterRequest>()))
            .ReturnsAsync(() =>
            {
                var active = _cart.Items.Count != 0 && item.HoldExpiresAtUtc > _clock.GetUtcNow().UtcDateTime;
                return new ProductsPagedResponse
                {
                    Page = 1, TotalCount = 1, AvailableCount = active ? 0 : 1,
                    StockCheckedAtUtc = _clock.GetUtcNow().UtcDateTime,
                    Items = [active ? Availability(item, 0) : offer]
                };
            });
        _cartService.Setup(s => s.AddToCartAsync(offer, 1, item.StartDate, item.EndDate))
            .Callback(() =>
            {
                _cart.Items.Add(item);
                _cartService.Raise(s => s.CartChanged += null, EventArgs.Empty);
            })
            .ReturnsAsync((CartUpdateResult)new CartUpdated());

        var page = Render<Products>();
        page.WaitForElement(".catalog-stock-note").TextContent.Should().Contain("Wolne sztuki: 1");
        await page.Find(".product-add-btn").ClickAsync();

        page.WaitForAssertion(() =>
        {
            page.Find(".catalog-cart-link").TextContent.Should().Contain("W koszyku · 1 szt.");
            page.Find(".catalog-cart-link").GetAttribute("href").Should().Be("cart");
            page.Find(".catalog-stock-note").TextContent.Should().Contain("Brak dodatkowych sztuk");
            page.Find(".product-add-btn").HasAttribute("disabled").Should().BeTrue();
        });
        await page.InvokeAsync(() => page.Instance.OnScreenResize(true));
        page.WaitForElement(".product-mobile-card .catalog-cart-link");
        page.Find(".product-mobile-cart-btn").HasAttribute("disabled").Should().BeTrue();

        await page.InvokeAsync(_clock.Pending!.Fire);
        page.WaitForAssertion(() =>
        {
            page.Find(".catalog-cart-link").TextContent.Should().Contain("bez rezerwacji");
            page.Find(".catalog-stock-note").TextContent.Should().Contain("Wolne sztuki: 1");
            page.Find(".product-mobile-cart-btn").HasAttribute("disabled").Should().BeTrue();
        });
        _apiService.Verify(s => s.GetProductsPagedAsync(It.IsAny<ProductFilterRequest>()), Times.Exactly(3));
        _cartService.Verify(s => s.RefreshHoldsIfNeededAsync(It.IsAny<TimeSpan?>()), Times.Never);
    }

    [Fact]
    public async Task OnlyAvailable_KeepsCartLinkAfterLastUnitAndRestoresResultWhenAnotherTabRemovesIt()
    {
        var now = DateTime.UtcNow;
        _clock.SetUtcNow(now);
        var item = SetUpReservedProduct(now);
        _cart.Items.Clear();
        var nav = Services.GetRequiredService<NavigationManager>();
        nav.NavigateTo(nav.Uri + "&available=true");
        var offer = Availability(item, 1);
        _apiService.Setup(s => s.GetProductsPagedAsync(It.Is<ProductFilterRequest>(r => r.Available == true)))
            .ReturnsAsync(() => _cart.Items.Count == 0
                ? new ProductsPagedResponse { Page = 1, TotalCount = 1, AvailableCount = 1, Items = [offer] }
                : new ProductsPagedResponse { Page = 1 });
        _cartService.Setup(s => s.AddToCartAsync(offer, 1, item.StartDate, item.EndDate))
            .Callback(() => _cart.Items.Add(item))
            .ReturnsAsync((CartUpdateResult)new CartUpdated());

        var page = Render<Products>();
        await page.WaitForElement(".product-add-btn").ClickAsync();
        page.WaitForElement(".catalog-cart-confirmed a").GetAttribute("href").Should().Be("cart");
        page.FindAll(".product-card").Should().BeEmpty();

        var old = _clock.Pending!;
        item.HoldExpiresAtUtc = now.AddMinutes(18);
        await page.InvokeAsync(() => _cartService.Raise(s => s.CartChanged += null, EventArgs.Empty));
        old.Stopped.Should().BeTrue();
        _clock.Pending!.Delay.Should().Be(TimeSpan.FromMinutes(18));
        _apiService.Verify(s => s.GetProductsPagedAsync(It.IsAny<ProductFilterRequest>()), Times.Exactly(2));

        _cart.Items.Clear();
        await page.InvokeAsync(() => _cartService.Raise(s => s.CartChanged += null, EventArgs.Empty));
        page.WaitForElement(".product-card .catalog-stock-note").TextContent.Should().Contain("Wolne sztuki: 1");
        page.FindAll(".catalog-cart-confirmed").Should().BeEmpty();
        page.Find(".product-add-btn").HasAttribute("disabled").Should().BeFalse();
        _clock.Pending!.Stopped.Should().BeTrue();
        _apiService.Verify(s => s.GetProductsPagedAsync(It.IsAny<ProductFilterRequest>()), Times.Exactly(3));
    }

    [Fact]
    public async Task ProductExpiry_RechecksFreeUnitsOnceWithoutRenewingOrAddingAnotherItem()
    {
        var now = PolishRentalTime.ToUtc(PolishRentalTime.TodayLocal.AddHours(13).AddMinutes(13));
        var clock = _clock;
        // A fast device clock must not wake the page before the server releases the unit.
        clock.SetUtcNow(now.AddMinutes(3));
        var item = SetUpReservedProduct(now);
        _apiService.Setup(s => s.GetProductForPeriodAsync(
                item.ProductId, It.IsAny<RentalPeriod>(), RentalTypeDto.Daily, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                var serverTime = clock.GetUtcNow().UtcDateTime.AddMinutes(-3);
                var result = Availability(item, serverTime >= item.HoldExpiresAtUtc ? 1 : 0);
                result.StockCheckedAtUtc = serverTime;
                return result;
            });
        var page = Render<ProductDetails>(p => p.Add(c => c.Id, item.ProductId));
        page.WaitForElement("[data-testid=product-reserved]").TextContent.Should().Contain("13:23:00");
        var first = clock.Pending!;
        first.Delay.Should().Be(TimeSpan.FromMinutes(10));

        // A refresh in the cart replaces this alarm without fetching the same stock.
        item.HoldExpiresAtUtc = now.AddMinutes(18);
        await page.InvokeAsync(() => _cartService.Raise(s => s.CartChanged += null, EventArgs.Empty));
        first.Stopped.Should().BeTrue();
        page.Find("[data-testid=product-reserved]").TextContent.Should().Contain("13:31:00");
        var current = clock.Pending!;
        current.Delay.Should().Be(TimeSpan.FromMinutes(18));
        await page.InvokeAsync(current.Fire);

        page.WaitForAssertion(() =>
        {
            page.FindAll("[data-testid=product-reserved]").Should().BeEmpty();
            page.Find("[data-testid=product-unconfirmed] a").GetAttribute("href").Should().Be("cart");
            page.Find(".booking-quantity").TextContent.Should().Contain("Wolne sztuki: 1");
            page.Find(".product-details-add-btn").HasAttribute("disabled").Should().BeTrue();
        });
        _apiService.Verify(s => s.GetProductForPeriodAsync(
            item.ProductId, It.IsAny<RentalPeriod>(), RentalTypeDto.Daily, It.IsAny<CancellationToken>()), Times.Exactly(2));
        _cartService.Verify(s => s.RefreshHoldsIfNeededAsync(It.IsAny<TimeSpan?>()), Times.Never);
        _cartService.Verify(s => s.EnsureHoldsAsync(), Times.Never);
        _cartService.Verify(s => s.AddToCartAsync(It.IsAny<ProductDto>(), It.IsAny<int>(),
            It.IsAny<DateTime?>(), It.IsAny<DateTime?>()), Times.Never);
        _cart.Items.Single().Quantity.Should().Be(1);
    }

    [Fact]
    public async Task ProductInAnotherTab_RefreshesOnQuantityChangeAndCancelsTimerOnRemoval()
    {
        var now = DateTime.UtcNow;
        var clock = _clock;
        clock.SetUtcNow(now);
        var item = SetUpReservedProduct(now);
        _apiService.Setup(s => s.GetProductForPeriodAsync(
                item.ProductId, It.IsAny<RentalPeriod>(), RentalTypeDto.Daily, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => Availability(item, 2 - _cart.TotalItems));
        var page = Render<ProductDetails>(p => p.Add(c => c.Id, item.ProductId));
        page.WaitForElement(".booking-quantity").TextContent.Should().Contain("Wolne sztuki: 1");
        item.Quantity = 2;
        await page.InvokeAsync(() => _cartService.Raise(s => s.CartChanged += null, EventArgs.Empty));
        page.WaitForAssertion(() =>
        {
            page.Find("[data-testid=product-reserved]").TextContent.Should().Contain("2 szt.");
            page.Find(".product-details-add-btn").HasAttribute("disabled").Should().BeTrue();
            page.FindAll(".booking-quantity").Should().BeEmpty();
            page.FindAll(".booking-warning").Should().BeEmpty();
        });
        var alarm = clock.Pending!;
        _cart.Items.Clear();
        await page.InvokeAsync(() => _cartService.Raise(s => s.CartChanged += null, EventArgs.Empty));
        page.WaitForElement(".booking-quantity").TextContent.Should().Contain("Wolne sztuki: 2");
        page.FindAll("[data-testid=product-reserved]").Should().BeEmpty();
        page.Find(".product-details-add-btn").HasAttribute("disabled").Should().BeFalse();
        alarm.Stopped.Should().BeTrue();
    }

    [Fact]
    public async Task ExpiryDuringInterruptedAdd_RechecksReleasedUnitsAndDoesNotBookOnItsOwn()
    {
        var now = DateTime.UtcNow;
        _clock.SetUtcNow(now);
        var item = SetUpReservedProduct(now);
        var firstOffer = Availability(item, 1);
        _apiService.SetupSequence(s => s.GetProductForPeriodAsync(
                item.ProductId, It.IsAny<RentalPeriod>(), RentalTypeDto.Daily, It.IsAny<CancellationToken>()))
            .ReturnsAsync(firstOffer).ReturnsAsync(Availability(item, 2));
        var pending = new TaskCompletionSource<CartUpdateResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        _cartService.Setup(s => s.AddToCartAsync(firstOffer, 1, item.StartDate, item.EndDate)).Returns(pending.Task);

        var page = Render<ProductDetails>(p => p.Add(c => c.Id, item.ProductId));
        var click = page.WaitForElement(".product-details-add-btn").ClickAsync();
        page.WaitForAssertion(() => page.Find(".product-details-add-btn").HasAttribute("disabled").Should().BeTrue());
        await page.InvokeAsync(_clock.Pending!.Fire);
        pending.SetException(new HttpRequestException("Przerwano połączenie"));
        await click;

        page.WaitForAssertion(() =>
        {
            page.Find(".booking-quantity").TextContent.Should().Contain("Wolne sztuki: 2");
            page.Find("[data-testid=product-unconfirmed]").TextContent.Should().Contain("bez aktywnej rezerwacji");
        });
        _cart.Items.Single().Quantity.Should().Be(1);
        _cartService.Verify(s => s.AddToCartAsync(firstOffer, 1, item.StartDate, item.EndDate), Times.Once);
        _cartService.Verify(s => s.RefreshHoldsIfNeededAsync(It.IsAny<TimeSpan?>()), Times.Never);
    }

    [Fact]
    public async Task ExpiredDuringLoad_RechecksBeforeShowingStockAndDoesNotLeaveAnAlarm()
    {
        var now = DateTime.UtcNow;
        _clock.SetUtcNow(now);
        var item = SetUpReservedProduct(now);
        var response = new TaskCompletionSource<ProductDto?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _apiService.SetupSequence(s => s.GetProductForPeriodAsync(
                item.ProductId, It.IsAny<RentalPeriod>(), RentalTypeDto.Daily, It.IsAny<CancellationToken>()))
            .Returns(response.Task).ReturnsAsync(Availability(item, 1));
        var page = Render<ProductDetails>(p => p.Add(c => c.Id, item.ProductId));

        await page.InvokeAsync(() => _clock.SetUtcNow(now.AddMinutes(11)));
        response.SetResult(Availability(item, 0));

        page.WaitForAssertion(() =>
        {
            page.Find(".booking-quantity").TextContent.Should().Contain("Wolne sztuki: 1");
            page.Find("[data-testid=product-unconfirmed] a").GetAttribute("href").Should().Be("cart");
            page.FindAll("[data-testid=product-reserved]").Should().BeEmpty();
        });
        _clock.Pending.Should().BeNull();
    }

    [Fact]
    public async Task RejectedLastUnit_RefreshesOfferEvenWhenTheShopHasNoCartLine()
    {
        var item = SetUpReservedProduct(DateTime.UtcNow);
        _cart.Items.Clear();
        var offer = Availability(item, 1);
        _apiService.SetupSequence(s => s.GetProductForPeriodAsync(
                item.ProductId, It.IsAny<RentalPeriod>(), RentalTypeDto.Daily, It.IsAny<CancellationToken>()))
            .ReturnsAsync(offer).ReturnsAsync(Availability(item, 0));
        _cartService.Setup(s => s.AddToCartAsync(offer, 1, item.StartDate, item.EndDate))
            .ReturnsAsync((CartUpdateResult)new ReservationRefused("Brak wolnych sztuk."));

        var page = Render<ProductDetails>(p => p.Add(c => c.Id, item.ProductId));
        await page.WaitForElement(".product-details-add-btn").ClickAsync();

        page.WaitForElement(".booking-warning").TextContent.Should().Contain("Brak wolnych sztuk");
        page.Find(".product-details-add-btn").HasAttribute("disabled").Should().BeTrue();
        page.FindAll("[data-testid=product-reserved]").Should().BeEmpty();
        _cart.Items.Should().BeEmpty();
    }

    [Fact]
    public async Task CartChangeWhileLoading_UsesTheNewestStockEvenWhenTheOfferIsStillPending()
    {
        var item = SetUpReservedProduct(DateTime.UtcNow);
        _cart.Items.Clear();
        var slow = new TaskCompletionSource<ProductDto?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _apiService.SetupSequence(s => s.GetProductForPeriodAsync(
                item.ProductId, It.IsAny<RentalPeriod>(), RentalTypeDto.Daily, It.IsAny<CancellationToken>()))
            .Returns(slow.Task).ReturnsAsync(Availability(item, 0));
        var page = Render<ProductDetails>(p => p.Add(c => c.Id, item.ProductId));

        _cart.Items.Add(item);
        await page.InvokeAsync(() => _cartService.Raise(s => s.CartChanged += null, EventArgs.Empty));
        slow.SetResult(Availability(item, 1));

        page.WaitForAssertion(() =>
        {
            page.Find("[data-testid=product-reserved]").TextContent.Should().Contain("1 szt.");
            page.FindAll(".booking-quantity").Should().BeEmpty();
            page.Find(".product-details-add-btn").HasAttribute("disabled").Should().BeTrue();
        });
        _apiService.Verify(s => s.GetProductForPeriodAsync(
            item.ProductId, It.IsAny<RentalPeriod>(), RentalTypeDto.Daily, It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task NextWindow_CarriesTheOriginalSearchAndHourlyTariffWithoutCreatingAHold()
    {
        var pickup = PolishRentalTime.TodayLocal.AddDays(10).AddHours(9);
        var end = pickup.AddHours(3);
        var next = pickup.AddDays(2);
        var id = Guid.NewGuid();
        var offer = new ProductDto
        {
            Id = id, TenantId = Guid.NewGuid(), Category = "Narty", Name = "Narty", HourlyPrice = 18.25m,
            DailyPrice = 100m, IsAvailable = false, AvailableQuantity = 0, FullyBooked = true,
            AvailabilityMessage = "Brak wolnych sztuk.",
            NextAvailable = new(PolishRentalTime.ToUtc(next), PolishRentalTime.ToUtc(next.AddHours(3)), 2, 54.75m)
        };
        Services.GetRequiredService<NavigationManager>().NavigateTo(
            $"products/{id}?category=Narty&pickup={RentalPeriod.Format(pickup)}&returnAt={RentalPeriod.Format(end)}&tariff=hourly");
        _apiService.Setup(s => s.GetProductForPeriodAsync(id, It.IsAny<RentalPeriod>(),
            RentalTypeDto.Hourly, It.IsAny<CancellationToken>())).ReturnsAsync(offer);
        var page = Render<ProductDetails>(p => p.Add(c => c.Id, id));
        foreach (var mobile in new[] { false, true })
        {
            await page.InvokeAsync(() => page.Instance.OnScreenResize(mobile));
            var suggestion = page.WaitForElement("[data-testid=product-next-window]");
            suggestion.TextContent.Should().Contain("54,75 zł").And.Contain("Wolne sztuki: 2");
            var url = Uri.UnescapeDataString(suggestion.QuerySelector("a")!.GetAttribute("href")!);
            url.Should().Be($"products/{id:D}?category=Narty&pickup={RentalPeriod.Format(next)}&returnAt={RentalPeriod.Format(next.AddHours(3))}&tariff=hourly");
            page.Find("[data-testid=product-pickup]").GetAttribute("value").Should().Be(RentalPeriod.Format(pickup));
        }
        _cartService.Verify(s => s.AddHourlyToCartAsync(It.IsAny<ProductDto>(), It.IsAny<RentalPeriod>(), It.IsAny<int>()), Times.Never);
        _cart.Items.Should().BeEmpty();

        _cart.Items.Add(new CartItem
        {
            ProductId = id, TenantId = offer.TenantId, ProductName = offer.Name, StartDate = pickup, EndDate = end,
            RentalType = RentalTypeDto.Hourly, HoursRented = 3, HoldId = Guid.NewGuid(), HoldExpiresAtUtc = DateTime.UtcNow.AddMinutes(10)
        });
        await page.InvokeAsync(() => _cartService.Raise(s => s.CartChanged += null, EventArgs.Empty));
        page.WaitForElement("[data-testid=product-reserved]");
        page.FindAll("[data-testid=product-next-window]").Should().BeEmpty();
    }

    [Fact]
    public void Details_UnavailableWindowShowsReasonAndRecoversAfterDateChange()
    {
        var id = Guid.NewGuid();
        var tenant = Guid.NewGuid();
        var pickup = PolishRentalTime.TodayLocal.AddDays(5).AddHours(9);
        Services.GetRequiredService<NavigationManager>().NavigateTo(
            $"products/{id}?pickup={RentalPeriod.Format(pickup)}&returnAt={RentalPeriod.Format(pickup.AddHours(6))}");
        _apiService.Setup(s => s.GetProductForPeriodAsync(id, It.IsAny<RentalPeriod>(), It.IsAny<RentalTypeDto>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid _, RentalPeriod p, RentalTypeDto _, CancellationToken _) => new ProductDto
            {
                Id = id, TenantId = tenant, Name = "Rower", DailyPrice = 98m,
                IsAvailable = p.Hours == 4, AvailableQuantity = p.Hours == 4 ? 1 : 0,
                PeriodPrice = p.Hours == 4 ? 98m : null,
                AvailabilityMessage = p.Hours == 4 ? null : "Brak wolnych sztuk w tym terminie."
            });
        var component = Render<ProductDetails>(parameters => parameters.Add(p => p.Id, id));
        component.Find(".booking-warning").TextContent.Should().Contain("Brak wolnych sztuk");
        component.Find("button.product-details-add-btn").HasAttribute("disabled").Should().BeTrue();
        component.Find("[data-testid=product-return]").Change(RentalPeriod.Format(pickup.AddHours(4)));
        component.WaitForAssertion(() =>
        {
            component.Find("button.product-details-add-btn").HasAttribute("disabled").Should().BeFalse();
            component.Find(".booking-quantity").TextContent.Should().Contain("Wolne sztuki: 1");
        });
        _cartService.Verify(s => s.AddToCartAsync(It.IsAny<ProductDto>(), It.IsAny<int>(),
            It.IsAny<DateTime?>(), It.IsAny<DateTime?>()), Times.Never);
    }

    [Fact]
    public void ProductDetails_AddingSecondProductKeepsExistingTenantTerms()
    {
        var tenantId = Guid.NewGuid();
        var canonicalStart = PolishRentalTime.TodayLocal.AddDays(3).AddHours(10);
        var canonicalEnd = canonicalStart.AddHours(4);
        var existingProduct = new ProductDto
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            TenantName = "Alpine Rent",
            Name = "Narty",
            DailyPrice = 100m,
            HourlyPrice = 30m,
            IsAvailable = true,
            AvailableQuantity = 3
        };
        var addedProduct = new ProductDto
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            TenantName = "Alpine Rent",
            Name = "Kask",
            DailyPrice = 40m,
            HourlyPrice = 12m,
            IsAvailable = true,
            AvailableQuantity = 5
        };
        _cart.AddItem(existingProduct, 1, canonicalStart, canonicalEnd);
        var existingItem = _cart.Items.Single();
        existingItem.RentalType = RentalTypeDto.Hourly;
        existingItem.HoursRented = 4;
        existingItem.HoldId = Guid.NewGuid();

        _apiService.Setup(service => service.GetProductForPeriodAsync(addedProduct.Id, It.IsAny<RentalPeriod>(), It.IsAny<RentalTypeDto>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(addedProduct);
        _apiService.Setup(service => service.GetTenantLocationsAsync(It.IsAny<Guid?>()))
            .ReturnsAsync([]);
        _cartService
            .Setup(service => service.AddHourlyToCartAsync(addedProduct,
                It.Is<RentalPeriod>(period => period.PickupLocal == canonicalStart && period.ReturnLocal == canonicalEnd && period.Hours == 4), 1))
            .Callback(() =>
            {
                _cart.AddItem(addedProduct, 1, canonicalStart, canonicalEnd);
                var addedItem = _cart.Items.Single(item => item.ProductId == addedProduct.Id);
                addedItem.RentalType = existingItem.RentalType;
                addedItem.HoursRented = existingItem.HoursRented;
                addedItem.HoldId = Guid.NewGuid();
            })
            .ReturnsAsync((CartUpdateResult)new CartUpdated());

        var component = Render<ProductDetails>(parameters => parameters
            .Add(page => page.Id, addedProduct.Id));

        component.WaitForElement("button.product-details-add-btn").Click();

        _cartService.Verify(service => service.AddHourlyToCartAsync(
            addedProduct,
            It.Is<RentalPeriod>(period => period.PickupLocal == canonicalStart && period.ReturnLocal == canonicalEnd && period.Hours == 4),
            1), Times.Once);
        _cartService.Verify(service => service.AddToCartAsync(
            addedProduct, It.IsAny<int>(), It.IsAny<DateTime?>(), It.IsAny<DateTime?>()), Times.Never);
        _cartService.Verify(service => service.UpdateRentalTypeAsync(
            It.IsAny<Guid>(),
            It.IsAny<RentalTypeDto>(),
            It.IsAny<int?>()), Times.Never);
        _cart.Items.Where(item => item.TenantId == tenantId)
            .Should().OnlyContain(item =>
                item.StartDate == canonicalStart &&
                item.EndDate == canonicalEnd &&
                item.RentalType == RentalTypeDto.Hourly &&
                item.HoursRented == 4);
    }

    [Fact]
    public void ProductDetails_ShowsPickupAddressAndResilientImagesOnBothLayouts()
    {
        var product = new ProductDto
        {
            Id = Guid.NewGuid(),
            TenantId = Guid.NewGuid(),
            TenantName = "Alpine Rent",
            Name = "Narty",
            PickupAddress = "ul. Górska 1",
            ImageUrl = "https://cdn.example.test/narty/w800.jpg",
            ImageVariantWidths = [400, 800, 1280],
            HasOriginalImage = true,
            DailyPrice = 100m,
            IsAvailable = true,
            AvailableQuantity = 2
        };
        var related = new ProductDto
        {
            Id = Guid.NewGuid(),
            TenantId = Guid.NewGuid(),
            TenantName = "Rowerownia Zakopane",
            Name = "Kijki",
            PickupAddress = "ul. Krupówki 9",
            ImageUrl = "https://cdn.example.test/kijki/w800.jpg",
            ImageVariantWidths = [400, 800],
            HasOriginalImage = true,
            DailyPrice = 20m,
            IsAvailable = true,
            AvailableQuantity = 3
        };
        _apiService.Setup(service => service.GetProductForPeriodAsync(product.Id, It.IsAny<RentalPeriod>(), It.IsAny<RentalTypeDto>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(product);
        _apiService.Setup(service => service.GetTenantLocationsAsync(It.IsAny<Guid?>())).ReturnsAsync([]);
        related.PeriodPrice = 40m;
        product.Alternatives = [related];

        var component = Render<ProductDetails>(parameters => parameters
            .Add(page => page.Id, product.Id));

        component.WaitForAssertion(() =>
        {
            component.Find(".product-details-info").TextContent
                .Should().Contain("Odbiór: ul. Górska 1");
            var mainImage = component.Find("img.product-details-image");
            mainImage.GetAttribute("src").Should().EndWith("/w1280.jpg");
            mainImage.GetAttribute("data-fallback-src").Should().Be(product.ImageUrl);
            var relatedImage = component.Find("img.related-product-image");
            relatedImage.GetAttribute("src").Should().EndWith("/w400.jpg");
            relatedImage.GetAttribute("data-fallback-src").Should().Be(related.ImageUrl);
            component.Find(".related-product-info").TextContent.Should().Contain("Inna wypożyczalnia");
            component.Find(".related-product-info").TextContent.Should().Contain("Rowerownia Zakopane");
            component.Find(".related-product-info").TextContent.Should().Contain("ul. Krupówki 9");
        });

        component.InvokeAsync(() => component.Instance.OnScreenResize(true));
        component.WaitForAssertion(() =>
        {
            component.Find(".product-mobile-description").TextContent
                .Should().Contain("Odbiór: ul. Górska 1");
            component.Find(".product-mobile-image img")
                .GetAttribute("data-fallback-src").Should().Be(product.ImageUrl);
        });
    }

    [Fact]
    public void SelectTenant_PersistsAndNavigatesWithStableTenantId()
    {
        var tenant = new TenantInfo { Id = Guid.NewGuid(), Name = "Ta sama nazwa" };
        _tenantListHandler.Tenants = [tenant];

        var component = Render<SelectTenant>();
        component.WaitForElement("div.cursor-pointer").Click();

        _localStorage.Verify(storage => storage.SetItemAsync(
            "selected_tenant_id", tenant.Id.ToString(), default), Times.Once);
        Services.GetRequiredService<NavigationManager>().Uri
            .Should().EndWith($"/products?tenantId={tenant.Id:D}");
    }

    [Fact]
    public async Task Products_DistinguishCategoryArtworkFromRealPhotosAndUnknownCategories()
    {
        ProductDto Item(string category, string? photo = null) => new()
        {
            Id = Guid.NewGuid(), TenantId = Guid.NewGuid(), Name = $"Sprzęt {category}",
            Category = category, FullImageUrl = photo, AvailableQuantity = 2, DailyPrice = 80m
        };
        var camera = Item("Kajaki", "/images/original-kayak.jpg");
        var missing = Item("  Kajaki ");
        var unknown = Item("Łyżwy");
        _apiService.Setup(s => s.GetProductsPagedAsync(It.IsAny<ProductFilterRequest>()))
            .ReturnsAsync(new ProductsPagedResponse
            {
                TotalCount = 3, Page = 1, TotalPages = 1, PageSize = 12, Items = [camera, missing, unknown]
            });

        var page = Render<Products>();
        void Verify(string selector)
        {
            var cards = page.FindAll(selector);
            cards.Should().HaveCount(3);
            cards[0].QuerySelector("img")!.GetAttribute("src").Should().Be(camera.FullImageUrl);
            cards[0].QuerySelector(".art-caption").Should().BeNull();
            var placeholder = cards[1].QuerySelector(".equipment-art")!;
            placeholder.GetAttribute("aria-label").Should().Contain("Brak zdjęcia produktu");
            placeholder.QuerySelector(".art-caption")!.TextContent.Should().Be("Ilustracja");
            var artwork = placeholder.QuerySelector("img")!;
            artwork.GetAttribute("src").Should().Be("/images/outdoors/kayak-384.webp");
            artwork.GetAttribute("srcset").Should().Contain("kayak.webp 768w");
            cards[2].QuerySelector("img").Should().BeNull();
            cards[2].TextContent.Should().Contain("Brak zdjęcia");
        }
        page.WaitForAssertion(() => Verify(".product-card"));
        await page.InvokeAsync(() => page.Instance.OnScreenResize(true));
        page.WaitForAssertion(() => Verify(".product-mobile-card"));
    }

    [Fact]
    public void CityBike_UsesMatchingIllustrationsInTheCatalogAndCartButNeverOverridesAPhoto()
    {
        var product = new ProductDto
        {
            Id = Guid.NewGuid(), Category = "Rowery", Name = "Rower miejski Marina"
        };
        var card = Render<SportRental.Client.Components.EquipmentPlaceholder>(p => p.Add(c => c.Product, product));
        card.Find(".equipment-art img").GetAttribute("src").Should().Be("/images/outdoors/city-bike-384.webp");
        card.Find("img").GetAttribute("srcset").Should().Contain("city-bike.webp 768w");
        card.Find(".art-caption").TextContent.Should().Be("Ilustracja");

        var line = new CartItem { ProductId = product.Id, ProductName = product.Name, ProductCategory = "Rower" };
        var thumbnail = Render<SportRental.Client.Components.CartThumbnail>(p => p.Add(c => c.Item, line));
        thumbnail.Find(".cart-art img").GetAttribute("src").Should().Be(card.Find("img").GetAttribute("src"));
        line.ProductImageUrl = "/photos/rower.webp";
        thumbnail.Render(p => p.Add(c => c.Item, line));
        thumbnail.Find("img").GetAttribute("src").Should().Be(line.ProductImageUrl);
        thumbnail.FindAll(".cart-art").Should().BeEmpty();

        CatalogCategory.Illustration("Rowery", " ROWER MIEJSKI ").Should().EndWith("/city-bike.webp");
        CatalogCategory.Illustration("Rowery", "Rower miejskiXYZ").Should().EndWith("/bikes.webp");
        CatalogCategory.Illustration("Rowery", "Rower górski").Should().EndWith("/bikes.webp");
        CatalogCategory.Illustration("Inne", "Rower miejski").Should().BeNull();
    }

    [Fact]
    public async Task ProductDetails_UsesLabelledIllustrationsWithoutOfferingAFalsePhotoZoom()
    {
        var item = new ProductDto
        {
            Id = Guid.NewGuid(), TenantId = Guid.NewGuid(), Name = "Rower górski", Category = "Rowery",
            DailyPrice = 80m, AvailableQuantity = 2
        };
        _apiService.Setup(s => s.GetProductForPeriodAsync(item.Id, It.IsAny<RentalPeriod>(), It.IsAny<RentalTypeDto>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(item);
        _apiService.Setup(s => s.GetTenantLocationsAsync(It.IsAny<Guid?>())).ReturnsAsync([]);
        var page = Render<ProductDetails>(p => p.Add(c => c.Id, item.Id));
        page.WaitForAssertion(() =>
        {
            page.Find(".product-details-image-placeholder img").GetAttribute("src").Should().EndWith("/bikes.webp");
            page.FindAll(".product-details-image-wrapper").Should().BeEmpty();
        });
        await page.InvokeAsync(() => page.Instance.OnScreenResize(true));
        page.WaitForAssertion(() =>
            page.Find(".product-mobile-image .art-caption").TextContent.Should().Be("Ilustracja"));
    }

    [Fact]
    public void Home_CategoryCardsUseExactCategoryFiltersAndContainsNoDeadRoutes()
    {
        var component = Render<Home>();
        var links = component.FindAll("a")
            .Select(element => element.GetAttribute("href"))
            .Where(href => href is not null)
            .ToList();
        var categoryLinks = component.FindAll("a.sr-category-card")
            .Select(element => element.GetAttribute("href"))
            .ToList();

        categoryLinks.Should().Equal(
            "products?category=Narty",
            "products?category=Snowboard",
            "products?category=Rower",
            "products?category=SUP");
        links.Should().Contain("my-rentals");
        links.Should().Contain("terms");
        links.Should().Contain("privacy");

        links.Should().NotContain(new[] { "rentals", "about", "faq" });
        component.Markup.Should().NotContain("500+");
        component.Markup.Should().NotContain("10k+");
        component.Markup.Should().NotContain("4.9");
        component.Markup.Should().NotContain("24/7");
        component.Markup.Should().NotContain("od 49 zł");
        component.Markup.Should().NotContain("Pełne ubezpieczenie");
        component.Markup.Should().NotContain("bez dodatkowych opłat");
        component.Markup.Should().Contain("Zobacz aktualną ofertę");
        component.Find("form[role=search]").GetAttribute("method").Should().Be("get");
        component.Find("form[role=search]").GetAttribute("action").Should().Be("products");
        component.Find("input[type=search]").GetAttribute("name").Should().Be("search");
        component.FindAll(".sr-category-card img").Should().HaveCount(4)
            .And.OnlyContain(img => img.GetAttribute("src")!.StartsWith("/images/outdoors/"));
        component.FindAll(".sr-category-card img").Should()
            .OnlyContain(img => img.GetAttribute("srcset")!.Contains("-384.webp 384w"));
        component.Find(".sr-hero-poster").GetAttribute("srcset").Should().Contain("768w").And.Contain("1536w");
    }

    private sealed class TenantListHandler : HttpMessageHandler
    {
        public List<TenantInfo> Tenants { get; set; } = [];

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = JsonContent.Create(Tenants)
            });
    }
}
