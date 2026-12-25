using System.Globalization;
using System.Security.Claims;
using Bunit;
using FluentAssertions;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using MudBlazor;
using MudBlazor.Services;
using SportRental.Client.Pages;
using SportRental.Client.Services;
using SportRental.Shared.Models;
using SportRental.Shared.Services;
using SportRental.Shared.Time;
using CartModel = SportRental.Shared.Models.Cart;

namespace SportRental.Client.Tests.Pages;

public sealed class CheckoutPresentationTests : AsyncBunitContext
{
    private readonly Mock<IApiService> _api = new();
    private readonly Mock<ICartService> _cart = new();
    private readonly Mock<ICustomerSessionService> _customerSession = new();

    public CheckoutPresentationTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddMudServices();
        Services.AddSingleton(_api.Object);
        Services.AddSingleton(_cart.Object);
        Services.AddSingleton(_customerSession.Object);
        Services.AddSingleton<AuthenticationStateProvider>(new AnonymousAuthenticationStateProvider());
        _cart
            .Setup(service => service.RefreshHoldsIfNeededAsync(It.IsAny<TimeSpan?>()))
            .Returns(Task.CompletedTask);
    }

    [Fact]
    public void Checkout_UsesQuotedItemSubtotalAndExplicitPolishCurrencyFormatting()
    {
        var productId = Guid.NewGuid();
        var tenantId = Guid.NewGuid();
        var cart = new CartModel
        {
            Items =
            [
                new CartItem
                {
                    ProductId = productId,
                    ProductName = "Narty sezonowe",
                    TenantId = tenantId,
                    TenantName = "Alpine Rent",
                    PickupAddress = "ul. Górska 1",
                    PickupCity = "Zakopane",
                    DailyPrice = 100m,
                    Quantity = 2,
                    StartDate = PolishRentalTime.TodayLocal.AddDays(1).AddHours(9),
                    EndDate = PolishRentalTime.TodayLocal.AddDays(2).AddHours(9)
                }
            ]
        };
        _cart.Setup(service => service.GetCart()).Returns(cart);
        _api
            .Setup(service => service.GetPaymentQuoteAsync(It.IsAny<PaymentQuoteRequest>()))
            .ReturnsAsync(new PaymentQuoteResponse
            {
                TotalAmount = 246.80m,
                DepositAmount = 61.70m,
                RentalCount = 1,
                Items =
                [
                    new PaymentQuoteItemBreakdown
                    {
                        ProductId = productId,
                        Subtotal = 246.80m
                    }
                ],
                Tenants =
                [
                    new TenantQuoteBreakdown
                    {
                        TenantId = tenantId,
                        TenantName = "Alpine Rent",
                        PickupAddress = "ul. Górska 1",
                        PickupCity = "Zakopane",
                        StartDateUtc = DateTime.UtcNow.AddDays(1),
                        EndDateUtc = DateTime.UtcNow.AddDays(2),
                        TotalAmount = 246.80m,
                        DepositAmount = 61.70m,
                        RentalTerms = new RentalTermsSummary
                        {
                            Title = "Regulamin Alpine Rent",
                            Version = "tenant-test",
                            ContentHash = "abc123",
                            Content = "Treść regulaminu",
                            UsesPlatformDefault = false
                        }
                    }
                ]
            });

        var originalCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");

            Render<MudPopoverProvider>();
            var component = Render<Checkout>();

            component.WaitForAssertion(() =>
            {
                component.Find(".checkout-item-price").TextContent.Trim()
                    .Should().Be("246,80 zł");
                component.Find(".checkout-summary-total").TextContent
                    .Should().Contain("61,70 zł");
                component.Find(".checkout-item-price").TextContent
                    .Should().NotContain("200");
                component.Find(".checkout-tenant-items-header").TextContent
                    .Should().Contain("Alpine Rent").And.Contain("Odbiór: ul. Górska 1, Zakopane");
                var tenantSummary = component.Find(".checkout-rental-group-summary").TextContent;
                tenantSummary.Should().Contain("Regulamin Alpine Rent");
                tenantSummary.Should().NotContain("Osobna rezerwacja");
            });
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
        }
    }

    [Fact]
    public void Checkout_BlocksPaymentAndShowsValidationMessagesForInvalidCustomerData()
    {
        var productId = Guid.NewGuid();
        var tenantId = Guid.NewGuid();
        var cart = new CartModel
        {
            Items =
            [
                new CartItem
                {
                    ProductId = productId,
                    ProductName = "Rower testowy",
                    TenantId = tenantId,
                    TenantName = "Rowerownia",
                    DailyPrice = 80m,
                    Quantity = 1,
                    StartDate = PolishRentalTime.NowLocal.AddDays(1),
                    EndDate = PolishRentalTime.NowLocal.AddDays(2)
                }
            ]
        };
        _cart.Setup(service => service.GetCart()).Returns(cart);
        _api
            .Setup(service => service.GetPaymentQuoteAsync(It.IsAny<PaymentQuoteRequest>()))
            .ReturnsAsync(new PaymentQuoteResponse
            {
                TotalAmount = 80m,
                DepositAmount = 20m,
                RentalCount = 1,
                Items = [new PaymentQuoteItemBreakdown { ProductId = productId, Subtotal = 80m }],
                Tenants =
                [
                    new TenantQuoteBreakdown
                    {
                        TenantId = tenantId,
                        TenantName = "Rowerownia",
                        StartDateUtc = DateTime.UtcNow.AddDays(1),
                        EndDateUtc = DateTime.UtcNow.AddDays(2),
                        TotalAmount = 80m,
                        DepositAmount = 20m,
                        RentalTerms = new RentalTermsSummary
                        {
                            Title = "Regulamin Rowerowni",
                            Version = "tenant-test",
                            ContentHash = "terms-hash",
                            Content = "Treść regulaminu"
                        }
                    }
                ]
            });

        Render<MudPopoverProvider>();
        var component = Render<Checkout>();

        component.WaitForElement(".checkout-submit-btn");
        component.Find("#checkout-fullname").Change("Jan Kowalski");
        component.Find("#checkout-email").Change("niepoprawny-email");
        component.Find(".checkout-tenant-legal-ack input").Change(true);
        component.Find(".checkout-legal-ack input").Change(true);

        component.WaitForAssertion(() =>
            component.Find(".checkout-submit-btn").HasAttribute("disabled").Should().BeFalse());
        component.Find(".checkout-submit-btn").Click();

        component.WaitForAssertion(() =>
        {
            component.Markup.Should().Contain("Podaj poprawny adres email.");
            component.Markup.Should().Contain("Telefon jest wymagany.");
        });
        _api.Verify(
            service => service.CreateGuestSessionAsync(It.IsAny<GuestSessionPayload>()),
            Times.Never);
        _api.Verify(
            service => service.CreateCheckoutSessionAsync(It.IsAny<CreateCheckoutSessionRequest>()),
            Times.Never);
    }

    [Fact]
    public void Checkout_AppliesAndRemovesDiscountCodeAndVoucher_UpdatingSummaryAndQuoteRequests()
    {
        var productId = Guid.NewGuid();
        var tenantId = Guid.NewGuid();
        var cart = new CartModel
        {
            Items =
            [
                new CartItem
                {
                    ProductId = productId,
                    ProductName = "Narty freeride",
                    TenantId = tenantId,
                    TenantName = "Tatra Ski",
                    DailyPrice = 100m,
                    Quantity = 2,
                    StartDate = PolishRentalTime.NowLocal.AddDays(2),
                    EndDate = PolishRentalTime.NowLocal.AddDays(3)
                }
            ]
        };
        _cart.Setup(service => service.GetCart()).Returns(cart);

        _api.Setup(service => service.ValidateDiscountCodeAsync(It.IsAny<DiscountValidateRequest>()))
            .ReturnsAsync((DiscountValidateRequest req) =>
                string.Equals(req.Code, "ZIMA20", StringComparison.OrdinalIgnoreCase)
                    ? new DiscountValidateResponse(true, 40m, null)
                    : new DiscountValidateResponse(false, 0m, "Kod nieznany."));

        _api.Setup(service => service.ValidateVoucherAsync(It.IsAny<VoucherValidateRequest>()))
            .ReturnsAsync((VoucherValidateRequest req) =>
                string.Equals(req.Code, "VCH-AAAA-BBBB-CCCC-DDDD", StringComparison.OrdinalIgnoreCase) && req.TenantId == tenantId
                    ? new VoucherValidateResponse(true, 100m, null)
                    : new VoucherValidateResponse(false, 0m, "Voucher nieznany."));

        _api.Setup(service => service.GetPaymentQuoteAsync(It.IsAny<PaymentQuoteRequest>()))
            .ReturnsAsync((PaymentQuoteRequest req) =>
            {
                var group = req.RentalGroups?.FirstOrDefault();
                var hasDiscount = string.Equals(group?.DiscountCode, "ZIMA20", StringComparison.OrdinalIgnoreCase);
                var hasVoucher = string.Equals(group?.VoucherCode, "VCH-AAAA-BBBB-CCCC-DDDD", StringComparison.OrdinalIgnoreCase);

                var subtotal = 200m;
                var discountAmount = hasDiscount ? 40m : 0m;
                var totalAfterDiscount = subtotal - discountAmount;
                var voucherAmount = hasVoucher ? Math.Min(100m, totalAfterDiscount) : 0m;
                var dueAtPickup = totalAfterDiscount - voucherAmount;

                return new PaymentQuoteResponse
                {
                    SubtotalBeforeDiscounts = subtotal,
                    DiscountAmount = discountAmount,
                    TotalAmount = totalAfterDiscount,
                    VoucherAmount = voucherAmount,
                    AmountDueAtPickup = dueAtPickup,
                    DepositAmount = 60m,
                    RentalCount = 1,
                    Items = [new PaymentQuoteItemBreakdown { ProductId = productId, Subtotal = subtotal }],
                    Tenants =
                    [
                        new TenantQuoteBreakdown
                        {
                            TenantId = tenantId,
                            TenantName = "Tatra Ski",
                            StartDateUtc = DateTime.UtcNow.AddDays(2),
                            EndDateUtc = DateTime.UtcNow.AddDays(3),
                            SubtotalBeforeDiscounts = subtotal,
                            AppliedDiscountCode = hasDiscount ? "ZIMA20" : null,
                            DiscountAmount = discountAmount,
                            TotalAmount = totalAfterDiscount,
                            AppliedVoucherCode = hasVoucher ? "VCH-AAAA-BBBB-CCCC-DDDD" : null,
                            VoucherAmount = voucherAmount,
                            AmountDueAtPickup = dueAtPickup,
                            DepositAmount = 60m,
                            RentalTerms = new RentalTermsSummary
                            {
                                Title = "Regulamin Tatra Ski",
                                Version = "v1",
                                ContentHash = "hash-tatra",
                                Content = "Treść regulaminu"
                            }
                        }
                    ]
                };
            });

        Render<MudPopoverProvider>();
        var component = Render<Checkout>();

        component.WaitForElement("[data-testid='checkout-discount-input']");

        // 1. Nieprawidłowy kod rabatowy prezentuje czytelny komunikat zwrotny
        component.Find("[data-testid='checkout-discount-input']").Input("zlykod");
        component.Find("[data-testid='checkout-apply-discount-btn']").Click();
        component.WaitForAssertion(() =>
            component.Find("[data-testid='checkout-promo-feedback']").TextContent
                .Should().Contain("Kod nieznany."));

        // 2. Prawidłowy kod rabatowy przelicza wycenę (200 -> 160 zł), pozostawiając depozyt 60 zł bez zmian
        component.Find("[data-testid='checkout-discount-input']").Input("zima20");
        component.Find("[data-testid='checkout-apply-discount-btn']").Click();
        component.WaitForAssertion(() =>
        {
            component.Find("[data-testid='checkout-applied-discount']").TextContent
                .Should().Contain("ZIMA20").And.Contain("40,00 zł");
            component.Find("[data-testid='checkout-summary-discount']").TextContent
                .Should().Contain("40,00 zł");
            component.Find(".checkout-summary-total").TextContent
                .Should().Contain("60,00 zł");
        });

        // 3. Prawidłowy voucher pomniejsza kwotę pozostałą przy odbiorze (160 - 100 = 60 zł)
        component.Find("[data-testid='checkout-voucher-input']").Input("vch-aaaa-bbbb-cccc-dddd");
        component.Find("[data-testid='checkout-apply-voucher-btn']").Click();
        component.WaitForAssertion(() =>
        {
            component.Find("[data-testid='checkout-applied-voucher']").TextContent
                .Should().Contain("VCH-AAAA-BBBB-CCCC-DDDD").And.Contain("100,00 zł");
            component.Find("[data-testid='checkout-summary-voucher']").TextContent
                .Should().Contain("100,00 zł");
            component.Find("[data-testid='checkout-summary-due-pickup']").TextContent
                .Should().Contain("60,00 zł");
        });

        // 4. Usunięcie vouchera i kodu rabatowego przywraca kwotę bazową 200,00 zł
        component.Find("[data-testid='checkout-remove-voucher-btn']").Click();
        component.WaitForAssertion(() =>
            component.FindAll("[data-testid='checkout-summary-voucher']").Should().BeEmpty());

        component.Find("[data-testid='checkout-remove-discount-btn']").Click();
        component.WaitForAssertion(() =>
        {
            component.FindAll("[data-testid='checkout-summary-discount']").Should().BeEmpty();
            component.Find(".checkout-summary").TextContent.Should().Contain("200,00 zł");
        });
    }

    [Fact]
    public async Task Checkout_NewPriceAtSubmitRequiresAnotherClickBeforeSavingTheCustomer()
    {
        var item = SetUpCart();
        var later = new TaskCompletionSource<PaymentQuoteResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        _api.SetupSequence(s => s.GetPaymentQuoteAsync(It.IsAny<PaymentQuoteRequest>()))
            .ReturnsAsync(Quote(item, 100m)).Returns(later.Task).ReturnsAsync(Quote(item, 120m));
        _api.Setup(s => s.CreateCheckoutSessionAsync(It.IsAny<CreateCheckoutSessionRequest>()))
            .ReturnsAsync((CheckoutStartResult)new ReservationRefused("Sesja została zakończona."));

        var page = RenderReadyToPay();
        var click = page.Find(".checkout-submit-btn").ClickAsync();
        page.WaitForAssertion(() =>
        {
            page.Find(".checkout-submit-btn").HasAttribute("disabled").Should().BeTrue();
            page.Find(".checkout-remove-btn").HasAttribute("disabled").Should().BeTrue();
            page.Find(".checkout-fields").HasAttribute("disabled").Should().BeTrue();
            page.Find("[data-testid=checkout-apply-discount-btn]").HasAttribute("disabled").Should().BeTrue();
        });
        later.SetResult(Quote(item, 120m));
        await click;

        page.Find("[data-testid=checkout-price-changed]").TextContent.Should().Contain("Wycena się zmieniła");
        page.Find(".checkout-submit-btn").TextContent.Should().Contain("36,00 zł");
        _api.Verify(s => s.CreateGuestSessionAsync(It.IsAny<GuestSessionPayload>()), Times.Never);
        _api.Verify(s => s.CreateCheckoutSessionAsync(It.IsAny<CreateCheckoutSessionRequest>()), Times.Never);
        await page.Find(".checkout-submit-btn").ClickAsync();
        _api.Verify(s => s.CreateGuestSessionAsync(It.IsAny<GuestSessionPayload>()), Times.Once);
        _api.Verify(s => s.CreateCheckoutSessionAsync(It.Is<CreateCheckoutSessionRequest>(
            r => r.ExpectedPrice != null && r.ExpectedPrice.Summary.DepositAmount == 36m &&
                 r.ExpectedPrice.Items[item.ProductId] == 120m)), Times.Once);
    }

    [Fact]
    public async Task Checkout_ServerPriceConflictRestoresAnEditableSummaryWithoutOpeningStripe()
    {
        var item = SetUpCart();
        _api.SetupSequence(s => s.GetPaymentQuoteAsync(It.IsAny<PaymentQuoteRequest>()))
            .ReturnsAsync(Quote(item, 100m))
            .ReturnsAsync(Quote(item, 100m))
            .ReturnsAsync(Quote(item, 130m));
        _api.Setup(s => s.CreateCheckoutSessionAsync(It.IsAny<CreateCheckoutSessionRequest>()))
            .ReturnsAsync((CheckoutStartResult)new CheckoutPriceChanged());

        var page = RenderReadyToPay();
        await page.Find(".checkout-submit-btn").ClickAsync();

        page.FindAll(".checkout-overlay").Should().BeEmpty();
        page.Find("[data-testid=checkout-price-changed]").TextContent.Should().Contain("Wycena się zmieniła");
        page.Find(".checkout-submit-btn").HasAttribute("disabled").Should().BeFalse();
        page.Find(".checkout-submit-btn").TextContent.Should().Contain("39,00 zł");
        page.Find("#checkout-fullname").GetAttribute("value").Should().Be("Jan Testowy");
        _api.Verify(s => s.CreateCheckoutSessionAsync(It.IsAny<CreateCheckoutSessionRequest>()), Times.Once);
        _cart.Verify(s => s.UpdateHoldExpirationsAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<DateTime>(), It.IsAny<Guid?>()), Times.Never);
    }

    [Fact]
    public async Task Checkout_TransientFailureKeepsBothCodesAndAllowsRemovingOnlyTheChosenOne()
    {
        var item = SetUpCart();
        var validating = new TaskCompletionSource<DiscountValidateResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        _api.Setup(s => s.ValidateDiscountCodeAsync(It.IsAny<DiscountValidateRequest>())).Returns(validating.Task);
        _api.Setup(s => s.ValidateVoucherAsync(It.IsAny<VoucherValidateRequest>()))
            .ReturnsAsync(new VoucherValidateResponse(true, 30m, null));
        var reads = new List<(string? Discount, string? Voucher)>();
        _api.Setup(s => s.GetPaymentQuoteAsync(It.IsAny<PaymentQuoteRequest>()))
            .ReturnsAsync((PaymentQuoteRequest request) =>
            {
                var group = request.RentalGroups.Single();
                reads.Add((group.DiscountCode, group.VoucherCode));
                if (reads.Count is 3 or 5)
                    throw new HttpRequestException("Temporary service failure");
                return Quote(item, 100m, group.DiscountCode, group.VoucherCode);
            });

        var page = RenderReadyToPay();
        page.Find("[data-testid=checkout-discount-input]").Input("NARTY");
        var apply = page.Find("[data-testid=checkout-apply-discount-btn]").ClickAsync();
        page.WaitForAssertion(() => page.Find(".checkout-submit-btn").HasAttribute("disabled").Should().BeTrue());
        validating.SetResult(new DiscountValidateResponse(true, 20m, null));
        await apply;
        page.Find("[data-testid=checkout-voucher-input]").Input("GORY");
        await page.Find("[data-testid=checkout-apply-voucher-btn]").ClickAsync();
        page.Find(".checkout-submit-btn").HasAttribute("disabled").Should().BeTrue();
        reads.Should().HaveCount(3);
        page.Find("[data-testid=checkout-drop-discount]").TextContent.Should().Contain("Test Sport");
        page.Find("[data-testid=checkout-drop-voucher]").TextContent.Should().Contain("Test Sport");

        page.Instance.OnScreenResize(true);
        page.WaitForElement(".checkout-mobile-summary");
        await page.Find("[data-testid=checkout-retry-quote]").ClickAsync();
        reads.Last().Should().Be(("NARTY", "GORY"));
        page.Find("[data-testid=checkout-summary-due-pickup]").TextContent.Should().Contain("50,00 zł");
        await page.InvokeAsync(() => _cart.Raise(s => s.CartChanged += null, EventArgs.Empty));
        page.WaitForElement("[data-testid=checkout-drop-discount]");
        await page.Find("[data-testid=checkout-drop-discount]").ClickAsync();
        reads.Should().HaveCount(6);
        reads.Last().Should().Be(((string?)null, "GORY"));
        page.Find("[data-testid=checkout-summary-due-pickup]").TextContent.Should().Contain("70,00 zł");
        page.FindAll("[data-testid=checkout-applied-discount]").Should().BeEmpty();
        page.Find("[data-testid=checkout-applied-voucher]").TextContent.Should().Contain("GORY");
    }

    [Fact]
    public async Task Checkout_RefusesAnIncompletePhoneAndClearsTheErrorAfterCorrection()
    {
        var item = SetUpCart();
        _api.Setup(s => s.GetPaymentQuoteAsync(It.IsAny<PaymentQuoteRequest>())).ReturnsAsync(Quote(item, 100m));
        var page = RenderReadyToPay();
        page.Find("input[inputmode=tel]").Input("12");
        await page.Find(".checkout-submit-btn").ClickAsync();

        page.Find(".checkout-form-card").TextContent.Should().Contain("Sprawdź numer telefonu i kierunkowy kraju.");
        _api.Verify(s => s.CreateGuestSessionAsync(It.IsAny<GuestSessionPayload>()), Times.Never);
        _api.Verify(s => s.CreateCheckoutSessionAsync(It.IsAny<CreateCheckoutSessionRequest>()), Times.Never);
        page.Find("input[inputmode=tel]").Input("600 700 800");
        page.WaitForAssertion(() =>
            page.Find(".checkout-form-card").TextContent.Should().NotContain("Sprawdź numer telefonu i kierunkowy kraju."));
    }

    private CartItem SetUpCart()
    {
        var start = PolishRentalTime.TodayLocal.AddDays(4).AddHours(9);
        var item = new CartItem
        {
            ProductId = Guid.NewGuid(), ProductName = "Narty", DailyPrice = 100m,
            TenantId = Guid.NewGuid(), TenantName = "Test Sport", StartDate = start, EndDate = start.AddHours(8),
            HoldId = Guid.NewGuid(), HoldExpiresAtUtc = DateTime.UtcNow.AddMinutes(10)
        };
        _cart.Setup(s => s.GetCart()).Returns(new CartModel { Items = [item] });
        _cart.Setup(s => s.EnsureHoldsAsync()).ReturnsAsync(true);
        _api.Setup(s => s.CreateGuestSessionAsync(It.IsAny<GuestSessionPayload>()))
            .ReturnsAsync(new GuestSessionResult
            {
                CustomerId = Guid.NewGuid(), Email = "test@example.test", FullName = "Jan Testowy", ExpiresIn = 1800
            });
        return item;
    }

    private static PaymentQuoteResponse Quote(CartItem item, decimal amount, string? discount = null, string? voucher = null)
    {
        var rebate = discount is null ? 0m : 20m;
        var credit = voucher is null ? 0m : 30m;
        return new PaymentQuoteResponse
        {
            SubtotalBeforeDiscounts = amount, DepositAmount = amount * .3m, RentalCount = 1,
            DiscountAmount = rebate, VoucherAmount = credit, TotalAmount = amount - rebate,
            AmountDueAtPickup = amount - rebate - credit,
            Items = [new() { ProductId = item.ProductId, Subtotal = amount, UnitPrice = amount }],
            Tenants = [new()
            {
                TenantId = item.TenantId, TenantName = item.TenantName, SubtotalBeforeDiscounts = amount,
                AppliedDiscountCode = discount, DiscountAmount = rebate, AppliedVoucherCode = voucher,
                VoucherAmount = credit, AmountDueAtPickup = amount - rebate - credit,
                TotalAmount = amount - rebate, DepositAmount = amount * .3m,
                StartDateUtc = PolishRentalTime.ToUtc(item.StartDate), EndDateUtc = PolishRentalTime.ToUtc(item.EndDate),
                RentalTerms = new() { ContentHash = "terms-1" }
            }]
        };
    }

    private IRenderedComponent<Checkout> RenderReadyToPay()
    {
        Render<MudPopoverProvider>();
        var page = Render<Checkout>();
        page.WaitForElement(".checkout-tenant-legal-ack input");
        page.Find("#checkout-fullname").Change("Jan Testowy");
        page.Find("#checkout-email").Change("test@example.test");
        page.FindComponents<MudTextField<string>>().First().Find("input").Input("600700800");
        page.Find(".checkout-tenant-legal-ack input").Change(true);
        page.Find(".checkout-legal-ack input").Change(true);
        page.WaitForAssertion(() => page.Find(".checkout-submit-btn").HasAttribute("disabled").Should().BeFalse());
        return page;
    }

    private sealed class AnonymousAuthenticationStateProvider : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync() =>
            Task.FromResult(new AuthenticationState(new ClaimsPrincipal(new ClaimsIdentity())));
    }
}
