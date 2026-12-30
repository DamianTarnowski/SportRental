using System.Globalization;
using System.Security.Claims;
using Bunit;
using AwesomeAssertions;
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

    [Fact]
    public async Task Checkout_StorageFailurePreservesTheExistingPaymentLinkWithoutReopeningTheForm()
    {
        var item = SetUpCart();
        var reference = Guid.NewGuid();
        var expires = DateTime.UtcNow.AddMinutes(40);
        const string link = "https://checkout.example.test/order";
        _api.Setup(s => s.GetPaymentQuoteAsync(It.IsAny<PaymentQuoteRequest>())).ReturnsAsync(Quote(item, 100m));
        _api.Setup(s => s.CreateCheckoutSessionAsync(It.IsAny<CreateCheckoutSessionRequest>()))
            .ReturnsAsync((CheckoutStartResult)new CheckoutSessionResponse("test", link, expires, expires, reference));
        _cart.Setup(c => c.UpdateHoldExpirationsAsync(It.Is<IReadOnlyCollection<Guid>>(ids =>
                ids.Count == 1 && ids.Contains(item.HoldId!.Value)), expires, reference))
            .ReturnsAsync((CartUpdateResult)new CartNotPersisted("Przeglądarka nie zapisała koszyka."));

        var page = RenderReadyToPay();
        await page.Find(".checkout-submit-btn").ClickAsync();

        page.Find("[data-testid=checkout-storage-warning] a").GetAttribute("href").Should().Be(link);
        page.FindAll(".checkout-overlay, .checkout-fields, button.checkout-submit-btn").Should().BeEmpty();
        _cart.Verify(c => c.UpdateHoldExpirationsAsync(It.IsAny<IReadOnlyCollection<Guid>>(), expires, reference), Times.Once);
        _api.Verify(s => s.CreateCheckoutSessionAsync(It.IsAny<CreateCheckoutSessionRequest>()), Times.Once);
    }

    [Fact]
    public async Task Receipt_IncompleteOrderNeverShowsPartialTotalsAndRefreshDoesNotCallFinalizationAgain()
    {
        var reference = Guid.NewGuid();
        var skis = ReceiptRental("Narty", 1, 150m);
        var bike = ReceiptRental("Rower", 2, 100m);
        var other = ReceiptRental("Inne zamówienie", 1, 999m);
        _api.Setup(s => s.FinalizeCheckoutSessionAsync("completed"))
            .ReturnsAsync(new FinalizeSessionResponse(true, "", skis.Id, [skis.Id, bike.Id],
                MarketplaceOrderNumber: "RS-12345", CartReference: reference));
        _api.SetupSequence(s => s.GetRentalSelectionAsync(It.Is<Guid[]>(ids => ids.SequenceEqual(new[] { skis.Id, bike.Id })), null, It.IsAny<CancellationToken>()))
            .ReturnsAsync([other, bike]).ReturnsAsync([other, bike, skis]);
        _cart.SetupSequence(c => c.CompleteCheckoutAsync(reference))
            .ReturnsAsync((CartUpdateResult)new ReservationRefused("Koszyk chwilowo zajęty."))
            .ReturnsAsync((CartUpdateResult)new CartUpdated());

        var page = ReceiptPage("completed");
        page.WaitForElement("[data-testid=receipt-cart-warning]");
        page.Find("h1").TextContent.Should().Be("Potwierdzenie rezerwacji");
        page.Find(".success-order-number").TextContent.Should().Contain("RS-12345");
        page.FindAll(".success-rental-group, .success-order-summary").Should().BeEmpty();
        await page.Find(".success-actions button").ClickAsync();

        page.FindAll(".success-rental-group h2").Select(h => h.TextContent).Should().Equal("Narty", "Rower");
        page.Find(".success-order-summary").TextContent.Should().Contain("250,00 zł").And.Contain("75,00 zł");
        page.Find(".success-rental-amounts").TextContent.Should().Contain("150,00 zł").And.Contain("45,00 zł");
        page.FindAll("[data-testid=receipt-cart-warning], .success-actions button").Should().BeEmpty();
        page.Markup.Should().NotContain("Inne zamówienie");
        _api.Verify(s => s.FinalizeCheckoutSessionAsync("completed"), Times.Once);
        _api.Verify(s => s.CreateCheckoutSessionAsync(It.IsAny<CreateCheckoutSessionRequest>()), Times.Never);
        _cart.Verify(c => c.CompleteCheckoutAsync(reference), Times.Exactly(2));
        _cart.Verify(c => c.ClearCartAsync(), Times.Never);
    }

    [Fact]
    public void Receipt_WithoutIdentifiersNeverPicksTheNewestRentalOrEmptiesTheCart()
    {
        _api.Setup(s => s.FinalizeCheckoutSessionAsync("legacy"))
            .ReturnsAsync(new FinalizeSessionResponse(true, "", null));
        _api.Setup(s => s.GetMyRentalsAsync(null, null, null, null))
            .ReturnsAsync([ReceiptRental("Obce zamówienie", 1, 230m)]);

        var page = ReceiptPage("legacy");
        page.WaitForElement(".success-actions");
        page.Find("h1").TextContent.Should().Be("Potwierdzenie rezerwacji");
        page.FindAll(".success-rental-group, .success-order-summary").Should().BeEmpty();
        page.Markup.Should().NotContain("Obce zamówienie");
        _api.Verify(s => s.GetMyRentalsAsync(null, null, null, null), Times.Never);
        _api.Verify(s => s.GetRentalSelectionAsync(It.IsAny<Guid[]>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()), Times.Never);
        _cart.Verify(c => c.CompleteCheckoutAsync(It.IsAny<Guid>()), Times.Never);
        _cart.Verify(c => c.ClearCartAsync(), Times.Never);
    }

    [Fact]
    public async Task Receipt_ConfirmedOrderSurvivesHistoryOutageAndRefreshRestoresTheWholeMarketplaceOrder()
    {
        var order = Guid.NewGuid();
        var first = ReceiptRental("Punkt południe", 1, 90m);
        var second = ReceiptRental("Punkt północ", 2, 80m);
        first.MarketplaceOrderId = second.MarketplaceOrderId = order;
        second.Status = "Cancelled";
        _api.Setup(s => s.FinalizeCheckoutSessionAsync("order"))
            .ReturnsAsync(new FinalizeSessionResponse(true, "", first.Id, MarketplaceOrderId: order));
        _api.SetupSequence(s => s.GetRentalSelectionAsync(It.IsAny<Guid[]>(), order, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("Temporary failure"))
            .ReturnsAsync([second, ReceiptRental("Kolejne zakupy", 1, 900m), first]);

        var page = ReceiptPage("order");
        page.WaitForElement(".success-actions button");
        page.Find("h1").TextContent.Should().Be("Potwierdzenie rezerwacji");
        await page.Find(".success-actions button").ClickAsync();
        page.FindAll(".success-rental-group h2").Select(h => h.TextContent).Should().Equal(first.TenantName, second.TenantName);
        page.Find(".rental-status.cancelled").TextContent.Trim().Should().Be("Anulowane");
        page.FindAll(".success-rental-amounts")[1].TextContent.Should().NotContain("Pozostało do zapłaty");
        _api.Verify(s => s.FinalizeCheckoutSessionAsync("order"), Times.Once);
    }

    [Fact]
    public async Task Receipt_ChangingSessionDiscardsLateConfirmationAndNeverRetriesARefund()
    {
        var pending = new TaskCompletionSource<FinalizeSessionResponse?>();
        _api.Setup(s => s.FinalizeCheckoutSessionAsync("old")).Returns(pending.Task);
        _api.Setup(s => s.FinalizeCheckoutSessionAsync("refunded"))
            .ReturnsAsync(new FinalizeSessionResponse(false, "", null, Refunded: true, Retryable: true));

        var page = ReceiptPage("old");
        page.Find("h1").TextContent.Should().Be("Sprawdzamy płatność");
        var navigation = Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>();
        await page.InvokeAsync(() => navigation.NavigateTo("checkout/success?session_id=refunded"));
        page.WaitForAssertion(() => page.Find("h1").TextContent.Should().Be("Płatność zwrócona"));
        await page.InvokeAsync(() => pending.SetResult(new FinalizeSessionResponse(true, "", Guid.NewGuid(), CartReference: Guid.NewGuid())));
        page.Find("h1").TextContent.Should().Be("Płatność zwrócona");
        page.FindAll("button, .success-icon").Should().BeEmpty();
        _api.Verify(s => s.FinalizeCheckoutSessionAsync("refunded"), Times.Once);
        _cart.Verify(c => c.CompleteCheckoutAsync(It.IsAny<Guid>()), Times.Never);
        _api.Verify(s => s.GetMyRentalsAsync(null, null, null, null), Times.Never);
        _api.Verify(s => s.GetRentalSelectionAsync(It.IsAny<Guid[]>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public void Receipt_NoSessionNeverSuggestsSuccessfulPaymentOrCallsTheProvider()
    {
        var page = ReceiptPage("");
        page.Find("h1").TextContent.Should().Be("Brak potwierdzenia rezerwacji");
        page.FindAll("button, .success-icon, .success-order-summary").Should().BeEmpty();
        _api.Verify(a => a.FinalizeCheckoutSessionAsync(It.IsAny<string>()), Times.Never);
        _cart.Verify(c => c.CompleteCheckoutAsync(It.IsAny<Guid>()), Times.Never);
    }

    [Fact]
    public async Task Receipt_RetryingCartCleanupRetainsOrderDetailsAndDoesNotCallHistoryAgain()
    {
        var item = ReceiptRental("Tatry", 1, 150m);
        item.OrderRentalCount = 1;
        var reference = Guid.NewGuid();
        _api.Setup(s => s.FinalizeCheckoutSessionAsync("cart"))
            .ReturnsAsync(new FinalizeSessionResponse(true, "", item.Id, CartReference: reference));
        _cart.SetupSequence(c => c.CompleteCheckoutAsync(reference))
            .ReturnsAsync((CartUpdateResult)new CartNotPersisted("Problem z zapisem"))
            .ThrowsAsync(new Microsoft.JSInterop.JSDisconnectedException("Tab disconnected"))
            .ReturnsAsync((CartUpdateResult)new CartUpdated());
        _api.Setup(s => s.GetRentalSelectionAsync(It.Is<Guid[]>(ids => ids.Single() == item.Id), null, It.IsAny<CancellationToken>()))
            .ReturnsAsync([item]);

        var page = ReceiptPage("cart");
        page.WaitForElement("[data-testid=receipt-cart-warning]");
        await page.Find(".success-actions button").ClickAsync();
        page.Find(".success-rental-group h2").TextContent.Should().Be(item.TenantName);
        page.Find(".success-actions button").HasAttribute("disabled").Should().BeFalse();
        await page.Find(".success-actions button").ClickAsync();
        page.FindAll("[data-testid=receipt-cart-warning]").Should().BeEmpty();
        page.Find(".success-order-summary").TextContent.Should().Contain("150,00 zł");
        _api.Verify(s => s.GetRentalSelectionAsync(It.IsAny<Guid[]>(), null, It.IsAny<CancellationToken>()), Times.Once);
        _api.Verify(s => s.FinalizeCheckoutSessionAsync("cart"), Times.Once);
        _cart.Verify(c => c.CompleteCheckoutAsync(reference), Times.Exactly(3));
    }

    [Fact]
    public async Task Receipt_WhenHistoryReturnsDifferentOrders_DoesNotSumThemOrRepeatSuccessfulCartCleanup()
    {
        var first = ReceiptRental("Tatry", 1, 150m);
        var second = ReceiptRental("Pieniny", 2, 100m);
        var reference = Guid.NewGuid();
        first.MarketplaceOrderId = Guid.NewGuid();
        second.MarketplaceOrderId = Guid.NewGuid();
        _api.Setup(s => s.FinalizeCheckoutSessionAsync("mixed"))
            .ReturnsAsync(new FinalizeSessionResponse(true, "", first.Id, [first.Id, second.Id], CartReference: reference));
        _cart.Setup(c => c.CompleteCheckoutAsync(reference)).ReturnsAsync((CartUpdateResult)new CartUpdated());
        _api.Setup(s => s.GetRentalSelectionAsync(It.IsAny<Guid[]>(), null, It.IsAny<CancellationToken>()))
            .ReturnsAsync([first, second]);

        var page = ReceiptPage("mixed");
        page.WaitForElement(".success-actions button");
        page.FindAll(".success-order-summary").Should().BeEmpty();
        second.MarketplaceOrderId = first.MarketplaceOrderId;
        await page.Find(".success-actions button").ClickAsync();
        page.Find(".success-order-summary").TextContent.Should().Contain("250,00 zł");
        _cart.Verify(c => c.CompleteCheckoutAsync(reference), Times.Once);
        _api.Verify(s => s.FinalizeCheckoutSessionAsync("mixed"), Times.Once);
    }

    private IRenderedComponent<CheckoutSuccess> ReceiptPage(string session)
    {
        var navigation = Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>();
        navigation.NavigateTo("checkout/success?session_id=" + session);
        return Render<CheckoutSuccess>();
    }

    private static MyRentalDto ReceiptRental(string shop, int order, decimal amount) => new()
    {
        Id = Guid.NewGuid(), TenantName = shop, OrderSequence = order, OrderRentalCount = 2,
        TotalAmount = amount, DepositAmount = amount * .3m, PaymentStatus = "DepositPaid", Status = "Confirmed",
        StartDateUtc = DateTime.UtcNow.AddDays(1), EndDateUtc = DateTime.UtcNow.AddDays(2)
    };

    [Fact]
    public async Task PrivateOrder_KeepsSavedBusinessDetailsEvenWhenThePaymentDoesNotOpen()
    {
        var item = SetUpCart();
        var profile = RegisterCustomer();
        _api.Setup(s => s.GetPaymentQuoteAsync(It.IsAny<PaymentQuoteRequest>())).ReturnsAsync(Quote(item, 100m));
        _api.Setup(s => s.UpdateCustomerAsync(profile.Id, It.IsAny<CreateCustomerRequest>())).ReturnsAsync(profile);
        _api.Setup(s => s.CreateCheckoutSessionAsync(It.IsAny<CreateCheckoutSessionRequest>()))
            .ReturnsAsync((CheckoutStartResult)new ReservationRefused("Sesja jest już zamknięta."));

        var page = RenderReadyToPay();
        page.Find("[data-testid=checkout-b2b-toggle]").Change(false);
        await page.Find(".checkout-submit-btn").ClickAsync();

        _api.Verify(s => s.UpdateCustomerAsync(profile.Id, It.Is<CreateCustomerRequest>(r =>
            r.KeepInvoiceDetails && r.ExpectedProfile == CustomerProfileSnapshot.From(profile))), Times.Once);
        _api.Verify(s => s.CreateCheckoutSessionAsync(It.Is<CreateCheckoutSessionRequest>(r =>
            r.CustomerId == profile.Id && r.Billing != null && r.Billing.Company == null)), Times.Once);
        _api.Verify(s => s.CreateGuestSessionAsync(It.IsAny<GuestSessionPayload>()), Times.Never);
        page.FindAll("[data-testid=checkout-company-nip]").Should().BeEmpty();

        page.Find("[data-testid=checkout-b2b-toggle]").Change(true);
        page.WaitForElement("[data-testid=checkout-company-name]").Change("  Inna firma  ");
        page.Find("[data-testid=checkout-company-nip]").Change("PL 526 104 08 28");
        await page.Find(".checkout-submit-btn").ClickAsync();
        _api.Verify(s => s.CreateCheckoutSessionAsync(It.Is<CreateCheckoutSessionRequest>(r =>
            r.Billing != null && r.Billing.Company != null && r.Billing.Company.Name == "Inna firma"
                && r.Billing.Company.Nip == "5261040828")), Times.Once);
        page.Find("[data-testid=checkout-company-name]").GetAttribute("value")!.Trim().Should().Be("Inna firma");
    }

    [Fact]
    public async Task ProfileChangedDuringCheckout_LeavesFieldsEditableAndDoesNotStartPayment()
    {
        var item = SetUpCart();
        var profile = RegisterCustomer();
        _api.Setup(s => s.GetPaymentQuoteAsync(It.IsAny<PaymentQuoteRequest>())).ReturnsAsync(Quote(item, 100m));
        _api.Setup(s => s.UpdateCustomerAsync(profile.Id, It.IsAny<CreateCustomerRequest>()))
            .ThrowsAsync(new HttpRequestException("Conflict", null, System.Net.HttpStatusCode.Conflict));
        var page = RenderReadyToPay();
        page.Find("[data-testid=checkout-b2b-toggle]").Change(false);
        page.Find("#checkout-notes").Change("Odbiór przy przystani");

        await page.Find(".checkout-submit-btn").ClickAsync();

        page.Find(".checkout-fields").HasAttribute("disabled").Should().BeFalse();
        _api.Verify(s => s.UpdateCustomerAsync(profile.Id, It.IsAny<CreateCustomerRequest>()), Times.Once);
        _api.Verify(s => s.CreateCheckoutSessionAsync(It.IsAny<CreateCheckoutSessionRequest>()), Times.Never);
        _api.Verify(s => s.CreateGuestSessionAsync(It.IsAny<GuestSessionPayload>()), Times.Never);
        page.Find(".checkout-submit-btn").HasAttribute("disabled").Should().BeTrue();
        profile.Address = "Aktualny adres";
        var fresh = CustomerProfileSnapshot.From(profile);
        _api.Setup(s => s.UpdateCustomerAsync(profile.Id, It.Is<CreateCustomerRequest>(r => r.ExpectedProfile == fresh)))
            .ReturnsAsync(profile);
        _api.Setup(s => s.CreateCheckoutSessionAsync(It.IsAny<CreateCheckoutSessionRequest>()))
            .ReturnsAsync((CheckoutStartResult)new ReservationRefused("Sesja jest już zamknięta."));
        await page.Find("[data-testid=checkout-profile-changed] button").ClickAsync();
        page.FindAll("[data-testid=checkout-profile-changed]").Should().BeEmpty();
        page.FindAll("[data-testid=checkout-company-nip]").Should().BeEmpty();
        page.Find(".checkout-submit-btn").HasAttribute("disabled").Should().BeFalse();
        await page.Find(".checkout-submit-btn").ClickAsync();
        _api.Verify(s => s.CreateCheckoutSessionAsync(It.Is<CreateCheckoutSessionRequest>(r =>
            r.Notes == "Odbiór przy przystani" && r.Billing != null && r.Billing.Company == null)), Times.Once);
    }

    private CustomerDto RegisterCustomer()
    {
        var saved = new CustomerDto
        {
            Id = Guid.NewGuid(), FullName = "Jan Testowy", Email = "test@example.test",
            PhoneNumber = "+48600700800", CompanyName = "Domyślna firma", Nip = "5252248481"
        };
        var user = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim("customer-id", saved.Id.ToString()), new Claim(ClaimTypes.Email, saved.Email)], "customer"));
        var provider = new Mock<AuthenticationStateProvider>();
        provider.Setup(p => p.GetAuthenticationStateAsync()).ReturnsAsync(new AuthenticationState(user));
        Services.AddSingleton(provider.Object);
        _api.Setup(s => s.GetCustomerAsync(saved.Id)).ReturnsAsync(saved);
        return saved;
    }

    [Fact]
    public void Checkout_PreviewShowsAQuoteWithoutRequestingCustomerDataOrPayment()
    {
        var item = SetUpCart();
        var quote = Quote(item, 115m);
        quote.IsPreview = true;
        quote.Tenants.Single().IsPreview = true;
        quote.Tenants.Single().PickupCity = "Zakopane";
        _api.Setup(s => s.GetPaymentQuoteAsync(It.IsAny<PaymentQuoteRequest>())).ReturnsAsync(quote);
        Render<MudPopoverProvider>();
        var page = Render<Checkout>();
        var summary = page.WaitForElement("[data-testid=checkout-preview]");
        summary.TextContent.Should().Contain("Test Sport").And.Contain("Zakopane").And.Contain("Narty");
        summary.TextContent.Should().Contain("115,00 zł").And.Contain("34,50 zł");
        page.FindAll("input, .checkout-submit-btn, .checkout-mobile-submit").Should().BeEmpty();
        summary.QuerySelector("a[href='cart']").Should().NotBeNull();
        _api.Verify(s => s.CreateGuestSessionAsync(It.IsAny<GuestSessionPayload>()), Times.Never);
        _api.Verify(s => s.CreateCheckoutSessionAsync(It.IsAny<CreateCheckoutSessionRequest>()), Times.Never);
    }

    [Fact]
    public async Task Checkout_IdentifiesSampleItemsInAMixedCartBeforeAskingForPersonalData()
    {
        var item = SetUpCart();
        var regular = new CartItem
        {
            ProductId = Guid.NewGuid(), ProductName = "Rower", TenantId = Guid.NewGuid(), TenantName = "Sklep",
            StartDate = item.StartDate, EndDate = item.EndDate, HoldId = Guid.NewGuid(), HoldExpiresAtUtc = item.HoldExpiresAtUtc
        };
        _cart.Setup(s => s.GetCart()).Returns(new CartModel { Items = [item, regular] });
        var preview = Quote(item, 115m);
        preview.IsPreview = true;
        preview.Tenants.Single().IsPreview = true;
        var normal = Quote(regular, 85m);
        preview.Tenants.Add(normal.Tenants.Single());
        preview.Items.Add(normal.Items.Single());
        preview.SubtotalBeforeDiscounts = preview.TotalAmount = preview.AmountDueAtPickup = 200m;
        preview.DepositAmount = 60m;
        var loading = new TaskCompletionSource<PaymentQuoteResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        _api.Setup(s => s.GetPaymentQuoteAsync(It.IsAny<PaymentQuoteRequest>())).Returns(loading.Task);
        Render<MudPopoverProvider>();
        var page = Render<Checkout>();
        page.WaitForElement("[data-testid=checkout-loading]");
        page.FindAll("#checkout-email, #checkout-mobile-email, .checkout-submit-btn").Should().BeEmpty();
        await page.InvokeAsync(() => loading.SetResult(preview));

        var summary = page.WaitForElement("[data-testid=checkout-preview]");
        summary.TextContent.Should().Contain("usuń pozycje z punktów").And.Contain("200,00 zł");
        var shops = summary.QuerySelectorAll("article");
        shops.Should().HaveCount(2);
        shops.Single(a => a.TextContent.Contains("Test Sport")).TextContent.Should().Contain("Przykład · usuń sprzęt");
        shops.Single(a => a.TextContent.Contains("Sklep")).TextContent.Should().NotContain("Przykład · usuń sprzęt");
        page.FindAll("#checkout-email, #checkout-mobile-email, .checkout-submit-btn").Should().BeEmpty();
        _api.Verify(s => s.CreateGuestSessionAsync(It.IsAny<GuestSessionPayload>()), Times.Never);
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
