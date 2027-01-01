using System.Security.Claims;
using AngleSharp.Html.Dom;
using AwesomeAssertions;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;
using Moq;
using MudBlazor;
using MudBlazor.Services;
using SportRental.Client.Components;
using SportRental.Client.Pages;
using SportRental.Client.Services;
using SportRental.Shared.Models;
using SportRental.Shared.Services;

namespace SportRental.Client.Tests.Pages;

public sealed class GoodsPurchaseTests : AsyncBunitContext
{
    private readonly BrowserStorage _storage = new();
    private readonly Shop _shop = new();
    private readonly Mock<IApiService> _api = new();
    private readonly SaleProductDto _wax = new()
    {
        Id = Guid.NewGuid(), TenantId = Guid.NewGuid(), TenantName = "Narty i spółka", City = "Zakopane", Name = "Swix PS7",
        Price = 45m, Available = 3, ShippingPrice = 15m
    };

    public GoodsPurchaseTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        _shop.Items.Add(_wax);
        Services.AddMudServices();
        Services.AddSingleton<IGoodsApi>(_shop);
        Services.AddSingleton<IGoodsCart>(new GoodsCart(_storage, _shop));
        Services.AddSingleton(_api.Object);
        Services.AddSingleton(Mock.Of<ICustomerSessionService>());
        Services.AddSingleton<AuthenticationStateProvider>(new Anonymous());
    }

    private IGoodsCart Cart => Services.GetRequiredService<IGoodsCart>();

    [Fact]
    public async Task CartSurvivesAReloadAndStopsAtTheStock()
    {
        (await Cart.AddAsync(_wax, 2)).Should().BeNull();
        var first = Cart.PurchaseId;
        (await Cart.AddAsync(_wax, 2)).Should().Contain("wszystkie dostępne sztuki (2)");
        Cart.PurchaseId.Should().Be(first);

        var reopened = new GoodsCart(_storage, _shop);
        await reopened.LoadAsync();
        reopened.Lines.Should().ContainSingle().Which.Quantity.Should().Be(2);
        reopened.PurchaseId.Should().Be(first);

        // Zmieniony koszyk to nadal ten sam zakup, więc serwer zamknie jego poprzednią płatność.
        await reopened.SetQuantityAsync(_wax.Id, 1);
        reopened.PurchaseId.Should().Be(first);
        var payment = Guid.NewGuid();
        await reopened.StartPaymentAsync(payment);
        await reopened.CompletePaymentAsync(payment);
        reopened.PurchaseId.Should().NotBe(first);
    }

    [Fact]
    public async Task PaidCartAsksAgainBeforeTheSecondPurchase()
    {
        await Cart.AddAsync(_wax, 1);
        var first = Cart.PurchaseId;
        _api.Setup(a => a.CreateGuestSessionAsync(It.IsAny<GuestSessionPayload>()))
            .ReturnsAsync(new GuestSessionResult { CustomerId = Guid.NewGuid(), Email = "ala@example.test", FullName = "Ala Testowa", ExpiresIn = 60 });
        _shop.Answer = new PurchaseSettled();
        var page = Open();
        FillBuyer(page);
        await page.Find("form").SubmitAsync();

        page.WaitForAssertion(() => page.Markup.Should().Contain("Płatność za te towary jest już rozliczona"));
        Cart.Lines.Should().ContainSingle();
        Cart.PurchaseId.Should().NotBe(first);
    }

    [Fact]
    public async Task PaidItemsLeaveTheCartButItemsChangedMeanwhileStay()
    {
        var tape = _wax with { Id = Guid.NewGuid(), Name = "Taśma" };
        var payment = Guid.NewGuid();
        await Cart.AddAsync(_wax);
        await Cart.AddAsync(tape);
        (await Cart.StartPaymentAsync(payment)).Should().BeTrue();
        await Cart.SetQuantityAsync(tape.Id, 2);

        await Cart.CompletePaymentAsync(payment);

        Cart.Lines.Should().ContainSingle().Which.Should().Match<GoodsLine>(l => l.Product.Name == "Taśma" && l.Quantity == 2);
    }

    [Fact]
    public async Task ReturningAfterPaymentWithoutTheConfirmationPageClearsWhatWasPaid()
    {
        var payment = Guid.NewGuid();
        await Cart.AddAsync(_wax);
        await Cart.StartPaymentAsync(payment);
        _shop.Purchases.Add(new() { Id = Guid.NewGuid(), CheckoutReference = payment });

        (await Cart.RefreshAsync()).Should().BeTrue();

        Cart.Lines.Should().BeEmpty();
    }

    [Fact]
    public async Task RefreshShowsTheNewPriceAndBlocksPiecesThatAreGone()
    {
        await Cart.AddAsync(_wax, 3);
        _shop.Items[0] = _wax with { Price = 50m, Available = 1 };

        await Cart.RefreshAsync();

        var order = new GoodsOrder(Cart);
        order.Total.Should().Be(150m);
        order.Problem.Should().Contain("Zostało tylko 1 szt.");
    }

    [Fact]
    public async Task EachShopChargesItsOwnShippingAndSharesTheAddress()
    {
        var pickupOnly = _wax with { Id = Guid.NewGuid(), TenantId = Guid.NewGuid(), TenantName = "Bez wysyłki", ShippingPrice = null, Price = 10m };
        await Cart.AddAsync(_wax);
        await Cart.AddAsync(pickupOnly);
        var order = new GoodsOrder(Cart);
        order.Ship(_wax.TenantId, true);
        order.Ship(pickupOnly.TenantId, true);

        order.Total.Should().Be(70m);
        order.Problem.Should().Contain("ulicę");
        (order.Street, order.PostalCode, order.City) = ("Leśna 7", "34500", "Zakopane");
        order.Problem.Should().BeNull();
        var request = order.ToRequest()!;
        request.Single(r => r.TenantId == pickupOnly.TenantId).Shipping.Should().BeNull();
        request.Single(r => r.TenantId == _wax.TenantId).Shipping.Should().Be(new CheckoutShipping(new("Leśna 7", "34-500", "Zakopane"), 15m));
    }

    [Fact]
    public void ShelfStaysHiddenUntilAShopSellsSomething()
    {
        _shop.Items.Clear();
        Render<GoodsShelf>().Markup.Trim().Should().BeEmpty();
    }

    [Fact]
    public void ShelfAddsToTheCartAndStopsAtTheStock()
    {
        _shop.Items[0] = _wax with { Available = 1 };
        SetRendererInfo(new Microsoft.AspNetCore.Components.RendererInfo("Server", true));
        var shelf = Render<GoodsShelf>();
        shelf.WaitForElement("[data-testid=goods-add-to-cart]").Click();

        shelf.WaitForAssertion(() => shelf.Find("[data-testid=goods-in-cart]").TextContent.Should().Contain("1 szt."));
        shelf.Find("[data-testid=goods-add-to-cart]").HasAttribute("disabled").Should().BeTrue();
    }

    [Fact]
    public async Task ShelfInTheCartSkipsWhatIsAlreadyChosen()
    {
        _shop.Items.Add(_wax with { Id = Guid.NewGuid(), Name = "Skrobak" });
        await Cart.AddAsync(_wax, 1);

        SetRendererInfo(new Microsoft.AspNetCore.Components.RendererInfo("Server", true));
        var shelf = Render<GoodsShelf>(p => p.Add(s => s.SkipChosen, true));

        shelf.WaitForAssertion(() => shelf.FindAll("[data-testid=goods-card]").Should().ContainSingle().Which.TextContent.Should().Contain("Skrobak"));
    }

    [Fact]
    public async Task LeavingThePageBeforeTheShelfLoads_DoesNotBreakTheConnection()
    {
        var reading = new TaskCompletionSource();
        var slow = new Mock<IGoodsCart>();
        slow.Setup(c => c.LoadAsync()).Returns(reading.Task);
        slow.SetupGet(c => c.Lines).Returns([]);
        Services.AddSingleton(slow.Object);
        Render<GoodsShelf>();

        await DisposeComponentsAsync();
        reading.SetResult();
        await Renderer.Dispatcher.InvokeAsync(() => { });

        Renderer.UnhandledException.IsCompleted.Should().BeFalse();
        _shop.Reads.Should().Be(0, "klient HTTP zamkniętej strony już nie istnieje");
    }

    [Fact]
    public async Task GuestBuysWaxWithShippingAndGoesStraightToPayment()
    {
        await Cart.AddAsync(_wax, 2);
        GuestSessionPayload? guest = null;
        _api.Setup(a => a.CreateGuestSessionAsync(It.IsAny<GuestSessionPayload>())).Callback<GuestSessionPayload>(p => guest = p)
            .ReturnsAsync(new GuestSessionResult { CustomerId = Guid.NewGuid(), Email = "ala@example.test", FullName = "Ala Testowa", ExpiresIn = 60 });
        var reference = Guid.NewGuid();
        _shop.Answer = new CheckoutSessionResponse("cs_1", "https://pay.example.test/cs_1", DateTime.UtcNow.AddMinutes(30), null, reference);
        var purchase = Cart.PurchaseId;
        var page = Open();

        page.Find("[data-testid=goods-shipping]").Change(true);
        page.Find("[data-testid=ship-street]").Change("Leśna 7");
        page.Find("[data-testid=ship-code]").Change("34500");
        page.Find("[data-testid=ship-city]").Change("Zakopane");
        page.Find("[data-testid=goods-total]").TextContent.Should().Be("105,00 zł");
        FillBuyer(page);
        await page.Find("form").SubmitAsync();

        page.WaitForAssertion(() => Services.GetRequiredService<NavigationManager>().Uri.Should().Be("https://pay.example.test/cs_1"));
        guest!.FullName.Should().Be("Ala Testowa");
        var sent = _shop.Requests.Should().ContainSingle().Subject;
        sent.PurchaseId.Should().Be(purchase);
        var sale = sent.Sales.Should().ContainSingle().Subject;
        sale.Items.Should().Equal(new CheckoutSaleItem(_wax.Id, 2, 45m));
        sale.Shipping!.Address.PostalCode.Should().Be("34-500");
        Cart.Lines.Should().ContainSingle().Which.Payment.Should().Be(reference);
    }

    [Fact]
    public async Task MissingAddressAndTermsStopTheGuestBeforeAnythingIsSent()
    {
        await Cart.AddAsync(_wax);
        var page = Open();
        await page.Find("form").SubmitAsync();
        page.Markup.Should().Contain("Zaakceptuj regulamin").And.Contain("Podaj poprawny adres e-mail");

        page.Find("[data-testid=goods-shipping]").Change(true);
        FillBuyer(page);
        await page.Find("form").SubmitAsync();

        page.Find("[data-testid=goods-problem]").TextContent.Should().Contain("ulicę i numer");
        _shop.Requests.Should().BeEmpty();
        _api.Verify(a => a.CreateGuestSessionAsync(It.IsAny<GuestSessionPayload>()), Times.Never);
    }

    [Fact]
    public async Task PriceChangedDuringCheckoutIsShownBeforeTheCustomerPays()
    {
        await Cart.AddAsync(_wax);
        _api.Setup(a => a.CreateGuestSessionAsync(It.IsAny<GuestSessionPayload>()))
            .ReturnsAsync(new GuestSessionResult { CustomerId = Guid.NewGuid(), Email = "ala@example.test", FullName = "Ala Testowa", ExpiresIn = 60 });
        _shop.Answer = new CheckoutPriceChanged();
        var page = Open();
        FillBuyer(page);
        _shop.Items[0] = _wax with { Price = 52m };

        await page.Find("form").SubmitAsync();

        page.WaitForAssertion(() => page.Find("[data-testid=goods-problem]").TextContent.Should().Contain("Cena się zmieniła"));
        page.Find("[data-testid=goods-total]").TextContent.Should().Be("52,00 zł");
        ((IHtmlButtonElement)page.Find("[data-testid=goods-pay]")).IsDisabled.Should().BeFalse();
    }

    [Theory]
    [InlineData(PurchaseStatus.Shipped, "Wysłane", "InPost 602677123")]
    [InlineData(PurchaseStatus.Cancelled, "Anulowane", "Zwrot pieniędzy jest w toku.")]
    [InlineData(PurchaseStatus.Refunded, "Zwrócone", "Pieniądze wróciły")]
    public void PurchaseTellsTheCustomerWhereTheParcelOrMoneyIs(PurchaseStatus status, string label, string detail)
    {
        var list = Render<PurchaseList>(p => p.Add(x => x.Purchases,
        [
            new PurchaseDto
            {
                Id = Guid.NewGuid(), Number = "TW-20270101-ABCDEF12", ShopName = "Narty i spółka", Status = status, Shipping = true,
                Address = new("Leśna 7", "34-500", "Zakopane"), Carrier = "InPost", TrackingNumber = "602677123", TotalAmount = 60m, ShippingAmount = 15m,
                CreatedAtUtc = DateTime.UtcNow, Lines = [new(_wax.Id, "Swix PS7", 1, 45m, 45m)]
            }
        ]));
        list.Find("[data-testid=purchase-status]").TextContent.Should().Be(label);
        list.Markup.Should().Contain(detail);
    }

    private IRenderedComponent<GoodsCheckout> Open()
    {
        Render<MudPopoverProvider>();
        var page = Render<GoodsCheckout>();
        page.WaitForElement("[data-testid=goods-pay]");
        return page;
    }

    private static void FillBuyer(IRenderedComponent<GoodsCheckout> page)
    {
        page.Find("#buyer-name").Change("Ala Testowa");
        page.Find("#buyer-email").Change("ala@example.test");
        page.Find("input[inputmode=tel]").Input("501202303");
        page.Find("[data-testid=goods-terms]").Change(true);
    }

    private sealed class Shop : IGoodsApi
    {
        internal List<SaleProductDto> Items { get; } = [];
        internal List<PurchaseDto> Purchases { get; } = [];
        internal List<CreateGoodsCheckoutRequest> Requests { get; } = [];
        internal CheckoutStartResult? Answer { get; set; }
        internal int Reads { get; private set; }

        public Task<SaleProductPage> ReadAsync(Guid? tenantId, IReadOnlyCollection<Guid>? ids, string? search, int take, CancellationToken ct)
        {
            Reads++;
            SaleProductDto[] found = [.. Items.Where(p => ids is null || ids.Contains(p.Id))];
            return Task.FromResult(new SaleProductPage(found, found.Length));
        }

        public Task<CheckoutStartResult> StartCheckoutAsync(CreateGoodsCheckoutRequest request, CancellationToken ct)
        {
            Requests.Add(request);
            return Task.FromResult(Answer ?? throw new InvalidOperationException("Test nie przewidział płatności."));
        }

        public Task<IReadOnlyList<PurchaseDto>> ReadPurchasesAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<PurchaseDto>>(Purchases);
    }

#pragma warning disable BL0016 // To zastępstwo przeglądarki, a nie jej wywołanie.
    private sealed class BrowserStorage : IJSRuntime
    {
        private readonly Dictionary<string, string?> _values = [];

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) => InvokeAsync<TValue>(identifier, default, args);

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
        {
            var key = (string)args![0]!;
            if (identifier == "localStorage.setItem")
                _values[key] = (string?)args[1];
            return ValueTask.FromResult(identifier == "localStorage.getItem" ? (TValue)(object?)_values.GetValueOrDefault(key)! : default!);
        }
    }

#pragma warning restore BL0016

    private sealed class Anonymous : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync() => Task.FromResult(new AuthenticationState(new ClaimsPrincipal(new ClaimsIdentity())));
    }
}
