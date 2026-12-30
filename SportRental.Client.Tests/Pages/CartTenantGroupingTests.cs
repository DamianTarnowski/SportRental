using Bunit;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using MudBlazor.Services;
using SportRental.Shared.Models;
using SportRental.Shared.Services;
using SportRental.Shared.Time;
using CartPage = SportRental.Client.Pages.Cart;

namespace SportRental.Client.Tests.Pages;

public sealed class CartTenantGroupingTests : AsyncBunitContext
{
    [Fact]
    public void Cart_GroupsItemsByTenantAndExplainsSeparatePickupsOnDesktopAndMobile()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddMudServices();

        var tenantA = Guid.NewGuid();
        var tenantB = Guid.NewGuid();
        var productA1 = Guid.NewGuid();
        var productA2 = Guid.NewGuid();
        var productB = Guid.NewGuid();
        var start = PolishRentalTime.TodayLocal.AddDays(2).AddHours(9);
        var end = start.AddDays(2);
        var cart = new Cart
        {
            Items =
            [
                CreateItem(productA1, tenantA, "Alpine Rent", "ul. Górska 12", "Zakopane", "Narty", start, end),
                CreateItem(productA2, tenantA, "Alpine Rent", "ul. Górska 12", "Zakopane", "Kask", start, end),
                CreateItem(
                    productB,
                    tenantB,
                    "Bike Point",
                    "ul. Wiślna 7",
                    "Kraków",
                    "Rower",
                    start,
                    start.AddHours(4),
                    RentalTypeDto.Hourly,
                    15m,
                    4)
            ]
        };

        cart.Items[0].ProductCategory = "Narty";
        cart.Items[0].ProductImageUrl = "/photos/skis.webp";
        cart.Items[2].Quantity = 3;

        var cartService = new Mock<ICartService>();
        cartService.Setup(service => service.GetCart()).Returns(cart);
        cartService.Setup(service => service.RefreshHoldsIfNeededAsync(It.IsAny<TimeSpan?>()))
            .Returns(Task.CompletedTask);

        var api = new Mock<IApiService>();
        api.Setup(service => service.GetPaymentQuoteAsync(It.IsAny<PaymentQuoteRequest>()))
            .ReturnsAsync(new PaymentQuoteResponse
            {
                TotalAmount = 420m,
                DepositAmount = 126m,
                RentalCount = 2,
                Items =
                [
                    new PaymentQuoteItemBreakdown { ProductId = productA1, UnitPrice = 100m, Subtotal = 200m },
                    new PaymentQuoteItemBreakdown { ProductId = productA2, UnitPrice = 20m, Subtotal = 40m },
                    new PaymentQuoteItemBreakdown { ProductId = productB, UnitPrice = 15m, Subtotal = 180m }
                ]
            });

        Services.AddSingleton(cartService.Object);
        Services.AddSingleton(api.Object);
        Render<MudBlazor.MudPopoverProvider>();

        var component = Render<CartPage>();

        component.WaitForAssertion(() =>
        {
            var groups = component.FindAll(".cart-tenant-group");
            groups.Should().HaveCount(2);
            groups.Single(group => group.TextContent.Contains("Alpine Rent", StringComparison.Ordinal))
                .TextContent.Should().Contain("Odbiór: ul. Górska 12, Zakopane").And.Contain("Narty").And.Contain("Kask");
            groups.Single(group => group.TextContent.Contains("Bike Point", StringComparison.Ordinal))
                .TextContent.Should().Contain("Odbiór: ul. Wiślna 7, Kraków").And.Contain("Rower");
            groups.Should().OnlyContain(group => group.QuerySelectorAll("input[type=datetime-local]").Length == 2);
            var bike = groups.Single(group => group.TextContent.Contains("Bike Point", StringComparison.Ordinal));
            bike.QuerySelector(".cart-item-price")!.TextContent.Should().Be("15,00 zł/godz.");
            bike.QuerySelector(".cart-product-link")!.GetAttribute("href").Should().EndWith("&tariff=hourly");
            component.Find(".cart-continue-btn").GetAttribute("href").Should().Be("products");
            component.Find("img.cart-item-image").GetAttribute("src").Should().Be("/photos/skis.webp");
            component.FindAll(".cart-art").Should().BeEmpty();
            component.FindAll(".cart-item-placeholder").Should().HaveCount(2);
            bike.QuerySelector(".cart-line-duration")!.TextContent.Should().Be("3 szt. · 4 godz.");
            bike.QuerySelector(".cart-item-total")!.TextContent.Should().Be("180,00 zł");
            bike.TextContent.Should().NotContain("70,00 zł");
            groups.Single(group => group.TextContent.Contains("Alpine Rent", StringComparison.Ordinal))
                .TextContent.Should().Contain("Średnio 100,00 zł/dzień").And.Contain("Średnio 20,00 zł/dzień");
            component.Find(".cart-multi-tenant-notice").TextContent
                .Should().Contain("osobną rezerwację").And.Contain("jedną płatnością");
            component.Markup.Should().Contain("Przejdź do podsumowania");
        });

        component.Instance.OnScreenResize(true);

        component.WaitForAssertion(() =>
        {
            component.FindAll(".cart-mobile-tenant-group").Should().HaveCount(2);
            component.FindAll(".cart-mobile-tenant-group")
                .Should().OnlyContain(group => group.QuerySelectorAll("input[type=datetime-local]").Length == 2);
            component.Markup.Should().Contain("2 punkty odbioru");
            component.Find(".cart-mobile-continue").GetAttribute("href").Should().Be("products");
            component.Find("img.cart-mobile-item-image").GetAttribute("src").Should().Be("/photos/skis.webp");
            component.Markup.Should().Contain("Alpine Rent");
            component.Markup.Should().Contain("Bike Point");
            component.Markup.Should().Contain("Typ wynajmu");
            component.FindAll(".cart-mobile-item-price").Select(price => price.TextContent)
                .Should().BeEquivalentTo(["Średnio 100,00 zł/dzień", "Średnio 20,00 zł/dzień", "15,00 zł/godz."]);
            component.FindAll(".cart-mobile-duration").Select(duration => duration.TextContent)
                .Should().BeEquivalentTo(["2 dni", "2 dni", "4 godz."]);
            component.FindAll(".cart-mobile-tenant-group")
                .Single(group => group.TextContent.Contains("Bike Point", StringComparison.Ordinal))
                .TextContent.Should().Contain("15,00 zł/godz.").And.NotContain("70,00 zł/dzień");
        });
    }

    [Fact]
    public async Task Cart_RefusesAnIncompleteQuoteAndCanRetryWithoutReplacingTheReservation()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddMudServices();

        var start = PolishRentalTime.TodayLocal.AddDays(2).AddHours(9);
        var item = CreateItem(Guid.NewGuid(), Guid.NewGuid(), "Port", "Molo 1", "Sopot", "Kajak", start, start.AddHours(8));
        var cart = new Cart { Items = [item] };
        var service = new Mock<ICartService>();
        service.Setup(s => s.GetCart()).Returns(cart);
        var api = new Mock<IApiService>();
        api.SetupSequence(s => s.GetPaymentQuoteAsync(It.IsAny<PaymentQuoteRequest>()))
            .ReturnsAsync(new PaymentQuoteResponse { TotalAmount = 999m, Items = [] })
            .ThrowsAsync(new HttpRequestException())
            .ReturnsAsync(new PaymentQuoteResponse
            {
                TotalAmount = 90m,
                DepositAmount = 27m,
                RentalCount = 1,
                Items = [new() { ProductId = item.ProductId, UnitPrice = 90m, Subtotal = 90m }]
            });
        Services.AddSingleton(service.Object);
        Services.AddSingleton(api.Object);
        Render<MudBlazor.MudPopoverProvider>();

        var page = Render<CartPage>();
        page.WaitForAssertion(() => page.Find(".cart-quote-error").TextContent.Should().Contain("wszystkich pozycji"));
        page.Find(".cart-summary").TextContent.Should().Contain("Wartość orientacyjna").And.NotContain("999,00");
        page.Find(".cart-line-duration").TextContent.Should().Contain("1 dzień");
        await page.Find(".cart-quote-error button").ClickAsync();
        page.Find(".cart-quote-error").TextContent.Should().Contain("Nie udało się");
        page.Instance.OnScreenResize(true);
        page.WaitForAssertion(() => page.Find(".cart-mobile-summary").TextContent.Should().Contain("Wartość orientacyjna"));
        await page.Find(".cart-quote-error button").ClickAsync();
        page.FindAll(".cart-quote-error").Should().BeEmpty();
        page.Find(".cart-mobile-summary").TextContent.Should().Contain("Wartość wynajmu").And.Contain("27,00 zł");
        page.Find(".cart-mobile-item-price").TextContent.Should().Be("90,00 zł/dzień");
        page.Find(".cart-mobile-total").TextContent.Should().Be("90,00 zł");
        page.Find(".cart-mobile-duration").TextContent.Should().Be("1 dzień");
        api.Verify(s => s.GetPaymentQuoteAsync(It.IsAny<PaymentQuoteRequest>()), Times.Exactly(3));
        service.Verify(s => s.RefreshHoldsIfNeededAsync(It.IsAny<TimeSpan?>()), Times.Once);
        service.Verify(s => s.EnsureHoldsAsync(), Times.Never);
    }

    [Fact]
    public async Task Cart_OpensInTheDetectedLayoutAndKeepsOfferDatesWhileLoadingFromStorage()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddMudServices();
        var start = PolishRentalTime.TodayLocal.AddDays(7).AddHours(9);
        var end = start.AddHours(8);
        var gear = new ProductDto
        {
            Id = Guid.NewGuid(), TenantId = Guid.NewGuid(), Name = "Narty 165", Category = "Narty", DailyPrice = 80m
        };
        var cart = new Cart();
        var storage = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = new Mock<ICartService>();
        service.Setup(s => s.GetCart()).Returns(cart);
        service.Setup(s => s.EnsureLoadedAsync()).Returns(storage.Task);
        var api = new Mock<IApiService>();
        api.Setup(s => s.GetPaymentQuoteAsync(It.IsAny<PaymentQuoteRequest>()))
            .ReturnsAsync(new PaymentQuoteResponse
            {
                TotalAmount = 80m, DepositAmount = 24m, RentalCount = 1,
                Items = [new() { ProductId = gear.Id, UnitPrice = 80m, Subtotal = 80m }]
            });
        Services.AddSingleton(service.Object);
        Services.AddSingleton(api.Object);
        var page = Render<CartPage>();
        await page.InvokeAsync(() => page.Instance.OnScreenResize(true));
        page.WaitForElement(".cart-opening [role=status]");
        page.FindAll(".cart-container, .cart-mobile-empty, .cart-empty").Should().BeEmpty();

        cart.AddItem(gear, 1, start, end);
        storage.SetResult();
        var period = $"pickup={Uri.EscapeDataString(RentalPeriod.Format(start))}&returnAt={Uri.EscapeDataString(RentalPeriod.Format(end))}";
        var product = $"products/{gear.Id:D}?tenantId={gear.TenantId:D}&{period}";
        page.WaitForAssertion(() =>
        {
            page.Find(".cart-mobile-item .cart-product-link").GetAttribute("href").Should().Be(product);
            page.Find(".cart-mobile-continue").GetAttribute("href").Should().Be($"products?{period}");
            page.Find(".cart-art img").GetAttribute("src").Should().Be("/images/outdoors/skis-384.webp");
            page.Find(".cart-art").GetAttribute("aria-label").Should().Contain("Brak zdjęcia produktu");
            page.Find(".cart-mobile-summary").TextContent.Should().Contain("24,00 zł");
        });
        await page.InvokeAsync(() => page.Instance.OnScreenResize(false));
        page.WaitForElement(".cart-item .cart-product-link").GetAttribute("href").Should().Be(product);
        page.Find(".cart-continue-btn").GetAttribute("href").Should().Be($"products?{period}");
        page.Find(".cart-art span").TextContent.Should().Be("Ilustracja");
        api.Verify(s => s.GetPaymentQuoteAsync(It.IsAny<PaymentQuoteRequest>()), Times.Once);
    }

    [Fact]
    public void Cart_ShowsStoredItemsOnSlowRefreshAndSurvivesATimeoutWithoutASecondAdd()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddMudServices();
        var past = PolishRentalTime.TodayLocal.AddDays(-4).AddHours(9);
        var item = CreateItem(Guid.NewGuid(), Guid.NewGuid(), "Port", "Molo 1", "Sopot", "Kajak", past,
            past.AddHours(3), RentalTypeDto.Hourly, 15m, 3);
        item.HoldExpiresAtUtc = DateTime.UtcNow.AddMinutes(-5);
        var cart = new Cart { Items = [item] };
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = new Mock<ICartService>();
        service.Setup(s => s.GetCart()).Returns(cart);
        service.Setup(s => s.RefreshHoldsIfNeededAsync(It.IsAny<TimeSpan?>())).Returns(pending.Task);
        var api = new Mock<IApiService>();
        api.Setup(s => s.GetPaymentQuoteAsync(It.IsAny<PaymentQuoteRequest>())).ThrowsAsync(new HttpRequestException());
        Services.AddSingleton(service.Object);
        Services.AddSingleton(api.Object);

        var page = Render<CartPage>();
        page.WaitForElement(".cart-check").TextContent.Should().Contain("Sprawdzam ważność");
        page.Find(".cart-product-link").TextContent.Should().Be("Kajak");
        page.Find(".cart-product-link").GetAttribute("href").Should().Be($"products/{item.ProductId:D}?tenantId={item.TenantId:D}");
        page.Find(".cart-remove-btn").HasAttribute("disabled").Should().BeTrue();
        pending.SetException(new TaskCanceledException());

        page.WaitForAssertion(() =>
        {
            page.Find(".cart-check a").GetAttribute("href").Should().Be("cart");
            page.Find(".cart-check").TextContent.Should().Contain("Sprzęt pozostaje w koszyku");
            page.Find(".cart-remove-btn").HasAttribute("disabled").Should().BeFalse();
            page.Find(".cart-hold-missing").TextContent.Should().Contain("Brak aktywnej rezerwacji");
        });
        cart.Items.Single().Quantity.Should().Be(1);
        service.Verify(s => s.AddToCartAsync(It.IsAny<ProductDto>(), It.IsAny<int>(),
            It.IsAny<DateTime?>(), It.IsAny<DateTime?>()), Times.Never);
    }

    [Fact]
    public async Task ChangingTariff_PreservesMinutesAndRefusesToShortenAMultiDayReservation()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddMudServices();
        var start = PolishRentalTime.TodayLocal.AddDays(5).AddHours(9);
        var end = start.AddMinutes(150);
        var item = CreateItem(Guid.NewGuid(), Guid.NewGuid(), "Port", "Molo 1", "Sopot", "Kajak", start, end,
            hourlyPrice: 15m);
        var longItem = CreateItem(Guid.NewGuid(), Guid.NewGuid(), "Góry", "Stok 2", "Karpacz", "Kask",
            start, start.AddDays(3), hourlyPrice: 10m);
        var cart = new Cart { Items = [item, longItem] };
        var service = new Mock<ICartService>();
        service.Setup(s => s.GetCart()).Returns(cart);
        service.Setup(s => s.UpdateTenantRentalTermsAsync(item.TenantId, start, end, RentalTypeDto.Hourly, 3))
            .Callback(() => { item.RentalType = RentalTypeDto.Hourly; item.HoursRented = 3; })
            .ReturnsAsync((CartUpdateResult)new CartUpdated());
        var moved = start.AddHours(1);
        service.Setup(s => s.UpdateTenantRentalTermsAsync(item.TenantId, moved, end.AddHours(1), RentalTypeDto.Hourly, 3))
            .ReturnsAsync((CartUpdateResult)new CartUpdated());
        var api = new Mock<IApiService>();
        api.Setup(s => s.GetPaymentQuoteAsync(It.IsAny<PaymentQuoteRequest>()))
            .ReturnsAsync(new PaymentQuoteResponse { TotalAmount = 280m, RentalCount = 2,
                Items = [new() { ProductId = item.ProductId, UnitPrice = 70m, Subtotal = 70m },
                    new() { ProductId = longItem.ProductId, UnitPrice = 70m, Subtotal = 210m }] });
        Services.AddSingleton(service.Object);
        Services.AddSingleton(api.Object);
        Render<MudBlazor.MudPopoverProvider>();
        var page = Render<CartPage>();
        page.WaitForElement(".cart-tenant-group");
        var groups = page.FindAll(".cart-tenant-group");
        groups.Single(g => g.TextContent.Contains("Góry")).QuerySelector("select")!.Change("1");
        service.Verify(s => s.UpdateTenantRentalTermsAsync(longItem.TenantId, It.IsAny<DateTime>(),
            It.IsAny<DateTime>(), It.IsAny<RentalTypeDto>(), It.IsAny<int?>()), Times.Never);
        longItem.EndDate.Should().Be(start.AddDays(3));

        page.FindAll(".cart-tenant-group").Single(g => g.TextContent.Contains("Port"))
            .QuerySelector("select")!.Change("1");
        service.Verify(s => s.UpdateTenantRentalTermsAsync(item.TenantId, start, end, RentalTypeDto.Hourly, 3), Times.Once);
        await page.InvokeAsync(() => page.Instance.OnScreenResize(true));
        page.WaitForAssertion(() => page.FindAll(".cart-mobile-duration")
            .Should().Contain(line => line.TextContent.Contains("2 godz. 30 min · opłata za 3 godz.")));
        var port = page.FindAll(".cart-mobile-tenant-group").Single(g => g.TextContent.Contains("Port"));
        port.QuerySelector("input[type=datetime-local]")!.Change(RentalPeriod.Format(moved));
        service.Verify(s => s.UpdateTenantRentalTermsAsync(item.TenantId, moved, end.AddHours(1), RentalTypeDto.Hourly, 3), Times.Once);
    }

    private static CartItem CreateItem(
        Guid productId,
        Guid tenantId,
        string tenantName,
        string pickupAddress,
        string pickupCity,
        string productName,
        DateTime start,
        DateTime end,
        RentalTypeDto rentalType = RentalTypeDto.Daily,
        decimal? hourlyPrice = null,
        int? hoursRented = null) => new()
    {
        ProductId = productId,
        ProductName = productName,
        TenantId = tenantId,
        TenantName = tenantName,
        PickupAddress = pickupAddress,
        PickupCity = pickupCity,
        DailyPrice = 70m,
        Quantity = 1,
        StartDate = start,
        EndDate = end,
        RentalType = rentalType,
        HourlyPrice = hourlyPrice,
        HoursRented = hoursRented,
        HoldId = Guid.NewGuid(),
        HoldExpiresAtUtc = DateTime.UtcNow.AddMinutes(10)
    };
}
