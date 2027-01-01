using Bunit;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using MudBlazor.Services;
using SportRental.Client.Pages;
using SportRental.Shared.Models;
using SportRental.Shared.Services;

namespace SportRental.Client.Tests.Pages;

public sealed class MyRentalsFlowTests : AsyncBunitContext
{
    private readonly Mock<IApiService> _api = new();

    public MyRentalsFlowTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddMudServices();
        Services.AddSingleton(_api.Object);
    }

    [Fact]
    public void MyRentals_ShowsHourlyTenantPickupPaymentAndItems()
    {
        var rental = CreateHourlyRental();
        HistoryResponses.Arrange(_api, rental);

        var component = Render<MyRentals>();

        component.WaitForAssertion(() =>
        {
            var text = component.Find(".rental-card").TextContent;
            text.Should().Contain("Rent Spot Kraków");
            text.Should().Contain("Punkt odbioru: Długa 1, Kraków");
            text.Should().Contain("Wynajem godzinowy");
            text.Should().Contain("4 godziny");
            text.Should().Contain("Depozyt opłacony");
            text.Should().Contain("Narty PRO\u00A0×\u00A02");
            text.Should().Contain("Opłacono za wynajem:");
            text.Should().Contain("Depozyt pobrany:");
            text.Should().Contain("125");
            text.Should().Contain("Do zapłaty za wynajem:");
            text.Should().Contain("500");
        });
    }

    [Fact]
    public void MyRentals_MobileViewKeepsTheSameFunctionalRentalData()
    {
        var rental = CreateHourlyRental();
        HistoryResponses.Arrange(_api, rental);
        var component = Render<MyRentals>();
        component.WaitForAssertion(() => component.FindAll(".rental-card").Should().ContainSingle());

        component.Instance.OnScreenResize(true);

        component.WaitForAssertion(() =>
        {
            var text = component.Find(".rental-mobile-card").TextContent;
            text.Should().Contain("Rent Spot Kraków");
            text.Should().Contain("Długa 1, Kraków");
            text.Should().Contain("Wynajem godzinowy");
            text.Should().Contain("4 godziny");
            text.Should().Contain("Depozyt opłacony");
            text.Should().Contain("Narty PRO\u00A0×\u00A02");
            text.Should().Contain("Opłacono za wynajem:");
            text.Should().Contain("Depozyt pobrany:");
            text.Should().Contain("Do zapłaty za wynajem:");
        });
    }

    [Fact]
    public void MyRentals_ShowsLoadFailureInsteadOfFalseEmptyState()
    {
        _api.Setup(s => s.GetRentalHistoryAsync(It.IsAny<RentalHistoryRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("offline"));

        var component = Render<MyRentals>();

        component.WaitForAssertion(() =>
        {
            component.Markup.Should().Contain("Nie udało się pobrać wypożyczeń");
            component.Markup.Should().Contain("Spróbuj ponownie");
            component.Markup.Should().NotContain("Nie masz jeszcze żadnych wypożyczeń");
        });
    }

    [Fact]
    public void RentalDetails_UsesDtoRentalTypeContactAndCanCancelFlag()
    {
        var rental = CreateHourlyRental();
        rental.CanCancel = false;
        rental.Status = "Confirmed";
        HistoryResponses.Arrange(_api, rental);

        var component = Render<RentalDetails>(parameters => parameters.Add(p => p.Id, rental.Id));

        component.WaitForAssertion(() =>
        {
            var text = component.Markup;
            text.Should().Contain("Rent Spot Kraków");
            text.Should().Contain("Długa 1, Kraków");
            text.Should().Contain("500 600 700");
            text.Should().Contain("kontakt@rent.example");
            text.Should().Contain("Wynajem godzinowy");
            text.Should().Contain("4 godziny");
            text.Should().Contain("Cena za godzinę");
            text.Should().Contain("Depozyt opłacony");
            text.Should().NotContain("Anuluj wypożyczenie");
            text.Should().NotContain("Wystaw opinię");
        });
    }

    [Fact]
    public void RentalDetails_ShowsCancellationOnlyWhenDtoAllowsIt()
    {
        var rental = CreateHourlyRental();
        rental.Status = "Pending";
        rental.CanCancel = true;
        HistoryResponses.Arrange(_api, rental);

        var component = Render<RentalDetails>(parameters => parameters.Add(p => p.Id, rental.Id));

        component.WaitForAssertion(() => component.Markup.Should().Contain("Anuluj wypożyczenie"));
    }

    [Fact]
    public void RentalDetails_ShowsDailyDurationAndDailyItemPrice()
    {
        var rental = CreateHourlyRental();
        rental.RentalType = RentalTypeDto.Daily;
        rental.HoursRented = null;
        rental.StartDateUtc = new DateTime(2026, 7, 14, 8, 0, 0, DateTimeKind.Utc);
        rental.EndDateUtc = new DateTime(2026, 7, 15, 20, 0, 0, DateTimeKind.Utc);
        HistoryResponses.Arrange(_api, rental);

        var component = Render<RentalDetails>(parameters => parameters.Add(p => p.Id, rental.Id));

        component.WaitForAssertion(() =>
        {
            component.Markup.Should().Contain("Wynajem dzienny");
            component.Markup.Should().Contain("2 dni");
            component.Markup.Should().Contain("Cena za dzień");
            component.Markup.Should().NotContain("Cena za godzinę");
        });
    }

    [Fact]
    public void ReviewAction_IsAvailableOnlyForCompletedRentalWithoutReview()
    {
        var completed = CreateHourlyRental();
        completed.Status = "Completed";
        completed.HasReview = false;

        var active = CreateHourlyRental();
        active.Id = Guid.NewGuid();
        active.Status = "Active";
        active.HasReview = false;

        HistoryResponses.Arrange(_api, completed, active);

        var component = Render<MyRentals>();

        component.WaitForAssertion(() =>
        {
            component.FindAll("button")
                .Count(button => button.TextContent.Contains("Oceń", StringComparison.Ordinal))
                .Should().Be(1);
        });
    }

    [Fact]
    public void MyRentals_SubtractsDepositRetainedForDamageFromOutstandingCharge()
    {
        var rental = CreateHourlyRental();
        rental.Status = "Completed";
        rental.PaidAmount = rental.TotalAmount;
        rental.DepositAmount = 300m;
        rental.DepositPaidAtUtc = DateTime.UtcNow.AddDays(-1);
        rental.ReturnDepositRefund = 200m;
        rental.DamageCharge = 100m;
        HistoryResponses.Arrange(_api, rental);

        var component = Render<MyRentals>();

        component.WaitForAssertion(() =>
        {
            var text = component.Find(".rental-card").TextContent;
            text.Should().Contain("Do zapłaty za wynajem: 0,00 zł");
            text.Should().Contain("Depozyt: zwrócono 200,00 zł, zatrzymano 100,00 zł");
        });
    }

    [Fact]
    public void MyRentals_GroupsMarketplaceRentalsAndShowsAggregateDepositRefund()
    {
        var orderId = Guid.NewGuid();
        var first = CreateHourlyRental();
        first.MarketplaceOrderId = orderId;
        first.MarketplaceOrderNumber = "RS-20260710-ABC12345";
        first.OrderSequence = 1;
        first.OrderRentalCount = 2;
        first.ReturnDepositRefund = 75m;
        first.DepositAmount = 125m;
        first.Status = "Completed";

        var second = CreateHourlyRental();
        second.Id = Guid.NewGuid();
        second.TenantId = Guid.NewGuid();
        second.TenantName = "Bike Point";
        second.MarketplaceOrderId = orderId;
        second.MarketplaceOrderNumber = first.MarketplaceOrderNumber;
        second.OrderSequence = 2;
        second.OrderRentalCount = 2;
        second.DepositAmount = 50m;
        second.PaymentStatus = "DepositRefunded";
        second.Status = "Cancelled";

        HistoryResponses.Arrange(_api, second, first);

        var component = Render<MyRentals>();

        component.WaitForAssertion(() =>
        {
            var order = component.Find(".rental-order-header").TextContent;
            order.Should().Contain("RS-20260710-ABC12345");
            order.Should().Contain("2 osobne rezerwacje");
            order.Should().Contain("Depozyt początkowy 175,00 zł");
            order.Should().Contain("Zwrócono 125,00 zł");
            component.FindAll(".rental-card").Should().HaveCount(2);
        });
    }

    [Fact]
    public void MyRentals_DisplaysPolishPromoAndVoucherStatuses_AndDstAwareDailyDuration()
    {
        var voucherRental = CreateHourlyRental();
        voucherRental.RentalType = RentalTypeDto.Daily;
        voucherRental.HoursRented = null;
        voucherRental.StartDateUtc = new DateTime(2026, 10, 24, 8, 0, 0, DateTimeKind.Utc);
        voucherRental.EndDateUtc = new DateTime(2026, 10, 25, 9, 0, 0, DateTimeKind.Utc); // 25h UTC przez zmianę czasu = 1 dzień
        voucherRental.TotalAmount = 200m;
        voucherRental.PaidAmount = 200m;
        voucherRental.DepositAmount = 0m;
        voucherRental.PaymentStatus = "VoucherPaid";
        voucherRental.PaymentMethod = "Voucher";

        var promoRental = CreateHourlyRental();
        promoRental.Id = Guid.NewGuid();
        promoRental.TenantName = "Snow Point Zakopane";
        promoRental.RentalType = RentalTypeDto.Daily;
        promoRental.HoursRented = null;
        promoRental.TotalAmount = 0m;
        promoRental.PaidAmount = 0m;
        promoRental.DepositAmount = 0m;
        promoRental.PaymentStatus = "DiscountCovered";
        promoRental.PaymentMethod = "DiscountCovered";

        HistoryResponses.Arrange(_api, voucherRental, promoRental);

        var component = Render<MyRentals>();

        component.WaitForAssertion(() =>
        {
            var text = component.Markup;
            text.Should().Contain("Wynajem dzienny · 1 dzień");
            text.Should().Contain("Opłacono voucherem");
            text.Should().Contain("Pokryto rabatem (100%)");
            text.Should().NotContain("VoucherPaid");
            text.Should().NotContain("DiscountCovered");
        });
    }

    [Fact]
    public void FilteredOrder_KeepsSequenceAndLinksToAllBookingsWithoutMisleadingTotals()
    {
        var rental = CreateHourlyRental();
        rental.OrderSequence = 2;
        rental.OrderRentalCount = 2;
        rental.MarketplaceOrderId = Guid.NewGuid();
        rental.MarketplaceOrderNumber = "RS-0201-ABC";
        var navigation = Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>();
        navigation.NavigateTo("my-rentals?q=%23ABC&status=active&page=2");
        _api.Setup(a => a.GetRentalHistoryAsync(It.Is<RentalHistoryRequest>(r =>
                r.Page == 2 && r.Status == "active" && r.Search == "#ABC"), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RentalHistoryPage([rental], new RentalHistoryCounts(21, 3, 0), 2, 21));
        var page = Render<MyRentals>();

        page.WaitForElement(".rental-card");
        page.Find(".booking-label").TextContent.Should().Contain("Rezerwacja 2 z 2");
        page.FindAll(".order-amounts").Should().BeEmpty();
        page.Find(".rental-order-header a").GetAttribute("href").Should().Be("my-rentals?q=RS-0201-ABC");
        page.Find(".booking-actions a").GetAttribute("href").Should()
            .Be($"my-rentals/{rental.Id:D}?q=%23ABC&status=active&page=2");
        page.Find("a[rel=prev]").GetAttribute("href").Should().Be("my-rentals?q=%23ABC&status=active");
        page.Find("a[rel=next]").GetAttribute("href").Should().Be("my-rentals?q=%23ABC&status=active&page=3");
        _api.Verify(a => a.GetMyRentalsAsync(null, null, null, null), Times.Never);
    }

    [Fact]
    public async Task HistorySearch_DiscardsAnOlderResultAfterANewerSearchAndResetsPagination()
    {
        var initial = CreateHourlyRental();
        var later = CreateHourlyRental();
        later.TenantName = "Punkt w Gdyni";
        var pending = new TaskCompletionSource<RentalHistoryPage>();
        var cancelled = false;
        var navigation = Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>();
        navigation.NavigateTo("my-rentals?status=active&page=2");
        _api.Setup(a => a.GetRentalHistoryAsync(It.IsAny<RentalHistoryRequest>(), It.IsAny<CancellationToken>()))
            .Returns((RentalHistoryRequest filter, CancellationToken ct) =>
            {
                if (filter.Search == "Narty")
                {
                    ct.Register(() => cancelled = true);
                    return pending.Task;
                }
                var item = filter.Search == "Gdynia" ? later : initial;
                return Task.FromResult(new RentalHistoryPage([item], new(11, 0, 0), filter.Page, 11));
            });
        var page = Render<MyRentals>();
        page.WaitForElement("#rental-query").Input("Narty");
        page.Find("form.history-search").Submit();
        page.WaitForAssertion(() => navigation.Uri.Should().EndWith("?q=Narty&status=active"));
        page.Find("#rental-query").Input(" Gdynia ");
        page.Find("form.history-search").Submit();
        page.WaitForAssertion(() => page.Find(".rental-card").TextContent.Should().Contain(later.TenantName));

        await page.InvokeAsync(() => pending.SetResult(new RentalHistoryPage([initial], new(1, 0, 0), 1, 1)));
        cancelled.Should().BeTrue();
        page.Find(".rental-card").TextContent.Should().Contain(later.TenantName).And.NotContain(initial.TenantName);
        navigation.Uri.Should().EndWith("my-rentals?q=Gdynia&status=active");
    }

    [Fact]
    public async Task RentalDetails_ReadsOnlyTheSelectedIdAndKeepsTheReturnPathDuringRapidNavigation()
    {
        var first = CreateHourlyRental();
        var current = CreateHourlyRental();
        current.TenantName = "Rower w górach";
        var pending = new TaskCompletionSource<List<MyRentalDto>>();
        var navigation = Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>();
        navigation.NavigateTo($"my-rentals/{first.Id:D}?status=active&q=%C5%81%C3%B3d%C5%BA&page=3");
        _api.Setup(a => a.GetRentalSelectionAsync(It.IsAny<Guid[]>(), null, It.IsAny<CancellationToken>()))
            .Returns((Guid[] ids, Guid? order, CancellationToken ct) =>
                ids.Single() == first.Id ? pending.Task : Task.FromResult(new List<MyRentalDto> { current }));

        var page = Render<RentalDetails>(p => p.Add(c => c.Id, first.Id));
        page.Render(p => p.Add(c => c.Id, current.Id));
        page.WaitForAssertion(() => page.Markup.Should().Contain(current.TenantName));
        await page.InvokeAsync(() => pending.SetResult([first]));
        page.Markup.Should().Contain(current.TenantName).And.NotContain(first.TenantName);
        page.FindAll("a[href]").Should().Contain(a =>
            a.GetAttribute("href") == "my-rentals?q=%C5%81%C3%B3d%C5%BA&status=active&page=3");
        _api.Verify(a => a.GetRentalSelectionAsync(It.Is<Guid[]>(ids => ids[0] == current.Id), null,
            It.IsAny<CancellationToken>()), Times.Once);
        _api.Verify(a => a.GetMyRentalsAsync(null, null, null, null), Times.Never);
    }

    [Fact]
    public void DailyRental_KeepsPickupAndReturnClockTimesAndNeverChargesACancelledBooking()
    {
        var rental = CreateHourlyRental();
        rental.RentalType = RentalTypeDto.Daily;
        rental.Status = "Cancelled";
        rental.PaymentStatus = "Refunded";
        rental.DepositPaidAtUtc = DateTime.UtcNow;
        rental.PaidAmount = 100m;
        rental.CreditedAmount = 0m;
        rental.AmountDue = 0m;
        HistoryResponses.Arrange(_api, rental);

        var page = Render<MyRentals>();
        var booking = page.WaitForElement(".rental-card").TextContent;
        booking.Should().Contain("14.07.2026, 10:00").And.Contain("14.07.2026, 14:00");
        booking.Should().Contain("Opłacono za wynajem: 0,00 zł").And.NotContain("Do zapłaty za wynajem:");
        booking.Should().NotContain("Depozyt pobrany:").And.Contain("Depozyt zwrócony: 125,00 zł");
    }

    [Fact]
    public void EarlyHandover_HidesThePickupPassAndShowsTheActualIssueTimeOnly()
    {
        var rental = CreateHourlyRental();
        rental.IssuedAtUtc = rental.StartDateUtc.AddHours(-1);
        rental.Status = "Active";
        HistoryResponses.Arrange(_api, rental);
        var page = Render<RentalDetails>(p => p.Add(c => c.Id, rental.Id));
        page.WaitForAssertion(() =>
        {
            page.Markup.Should().Contain("Wydano 14.07.2026, 09:00").And.Contain("Planowany zwrot sprzętu");
            page.Markup.Should().NotContain("Sprzęt został zwrócony").And.NotContain("Karta odbioru rezerwacji");
        });
    }

    [Fact]
    public void ExpiredSession_ShowsLoginAndGuestRecoveryInsteadOfANetworkRetry()
    {
        var navigation = Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>();
        navigation.NavigateTo("my-rentals?status=completed&page=2");
        _api.Setup(a => a.GetRentalHistoryAsync(It.IsAny<RentalHistoryRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("expired", null, System.Net.HttpStatusCode.Unauthorized));

        var page = Render<MyRentals>();
        var notice = page.WaitForElement("[data-testid=rental-sign-in]");
        notice.QuerySelector("a[href^='login']")!.GetAttribute("href").Should()
            .Be("login?returnUrl=my-rentals%3Fstatus%3Dcompleted%26page%3D2");
        notice.QuerySelector("a[href='guest-access']").Should().NotBeNull();
        page.Markup.Should().NotContain("Spróbuj ponownie").And.NotContain("Nie masz jeszcze");
    }

    [Fact]
    public void SignedInOwnerWithoutBookingsSeesTheEmptyHistoryInsteadOfALogin()
    {
        _api.Setup(a => a.GetRentalHistoryAsync(It.IsAny<RentalHistoryRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("not a customer", null, System.Net.HttpStatusCode.Forbidden));

        var page = Render<MyRentals>();

        page.WaitForAssertion(() => page.Find(".history-state h2").TextContent.Should().Be("Nie masz jeszcze żadnych wypożyczeń"));
        page.Find(".history-state a").GetAttribute("href").Should().Be("products");
        page.FindAll("[data-testid=rental-sign-in]").Should().BeEmpty();
        page.Markup.Should().NotContain("Spróbuj ponownie");
    }

    [Fact]
    public void CompletedBooking_LinksOnlyToPublishedEquipmentWithoutCopyingHistoricalDates()
    {
        var rental = CreateHourlyRental();
        rental.Status = "Completed";
        rental.Items[0].CanBookAgain = true;
        rental.Items.Add(new MyRentalItemDto
        {
            ProductId = Guid.NewGuid(), ProductName = "Archiwalny kask", Quantity = 1, CanBookAgain = false
        });
        HistoryResponses.Arrange(_api, rental);

        var page = Render<RentalDetails>(p => p.Add(c => c.Id, rental.Id));
        page.WaitForElement("a.repeat");
        page.FindAll("a.repeat").Should().ContainSingle().Which.GetAttribute("href").Should()
            .Be($"products/{rental.Items[0].ProductId:D}?tenantId={rental.TenantId:D}");
        page.Markup.Should().Contain("Archiwalny kask").And.NotContain("Karta odbioru rezerwacji");
        _api.Verify(a => a.CreateHoldAsync(It.IsAny<CreateHoldRequest>()), Times.Never);
    }

    [Fact]
    public async Task ConfirmationDialogOpenedForAnotherPage_NeverCancelsTheNewlyViewedBooking()
    {
        var first = CreateHourlyRental();
        var second = CreateHourlyRental();
        first.CanCancel = second.CanCancel = true;
        second.TenantName = "Drugi punkt";
        HistoryResponses.Arrange(_api, first, second);
        var dialogs = Render<MudBlazor.MudDialogProvider>();
        var page = Render<RentalDetails>(p => p.Add(c => c.Id, first.Id));
        await page.WaitForElement("button.cancel").ClickAsync();
        var confirm = dialogs.WaitForElement("[data-testid=confirm-dialog-accept]");
        dialogs.Markup.Should().Contain(first.TenantName);
        page.Render(p => p.Add(c => c.Id, second.Id));
        page.WaitForAssertion(() => page.Markup.Should().Contain(second.TenantName));

        await confirm.ClickAsync();
        _api.Verify(a => a.RequestCancellationAsync(It.IsAny<Guid>()), Times.Never);
        _api.Verify(a => a.CancelRentalAsync(It.IsAny<Guid>()), Times.Never);
    }

    [Fact]
    public async Task RefusedCancellation_RefreshesTheBookingAndDisplaysTheReason()
    {
        var rental = CreateHourlyRental();
        rental.CanCancel = true;
        HistoryResponses.Arrange(_api, rental);
        _api.Setup(a => a.RequestCancellationAsync(rental.Id))
            .ReturnsAsync(() =>
            {
                rental.Status = "Active";
                rental.IssuedAtUtc = rental.StartDateUtc;
                rental.CanCancel = false;
                return (BookingCancellation)new ReservationRefused("Punkt wydał już ten sprzęt.");
            });
        var dialogs = Render<MudBlazor.MudDialogProvider>();
        var page = Render<RentalDetails>(p => p.Add(c => c.Id, rental.Id));
        await page.WaitForElement("button.cancel").ClickAsync();
        await dialogs.WaitForElement("[data-testid=confirm-dialog-accept]").ClickAsync();

        page.WaitForAssertion(() =>
        {
            page.Find("[role=alert]").TextContent.Should().Contain("Punkt wydał już ten sprzęt.");
            page.FindAll("button.cancel, .rental-pickup-pass").Should().BeEmpty();
            page.Markup.Should().Contain("Wydano");
        });
        _api.Verify(a => a.RequestCancellationAsync(rental.Id), Times.Once);
    }

    [Fact]
    public void DamagePayment_ShowsTheDepositAndSeparateReceiptWithoutIncreasingTheRentalPrice()
    {
        var rental = CreateHourlyRental();
        rental.Status = "Completed";
        rental.PaymentStatus = "Paid";
        rental.PaidAmount = rental.TotalAmount;
        rental.DepositPaidAtUtc = rental.StartDateUtc;
        rental.ReturnDepositRefund = 25m;
        rental.DamageCharge = 135m;
        rental.DepositAppliedToDamage = 100m;
        rental.DamagePaidAmount = 35m;
        rental.DamagePaidAtUtc = rental.EndDateUtc;
        HistoryResponses.Arrange(_api, rental);

        var details = Render<RentalDetails>(p => p.Add(c => c.Id, rental.Id));
        var text = details.WaitForElement(".payments").TextContent;
        text.Should().Contain("Opłacono za wynajem500,00 zł").And.Contain("Opłata za uszkodzenia135,00 zł");
        text.Should().Contain("Pokryto z depozytu100,00 zł").And.Contain("Dopłacono za uszkodzenia35,00 zł");
        text.Should().Contain("Pozostało do zapłaty0,00 zł").And.Contain("Dopłatę za uszkodzenia zapisano");
    }

    [Fact]
    public void UncollectedDeposit_DoesNotShowAsWithheldOrHideTheDamageDue()
    {
        var rental = CreateHourlyRental();
        rental.Status = "Completed";
        rental.PaidAmount = rental.TotalAmount;
        rental.PaymentStatus = "Paid";
        rental.DamageCharge = 45m;
        rental.ReturnDepositRefund = 0m;
        HistoryResponses.Arrange(_api, rental);

        var history = Render<MyRentals>();
        var text = history.WaitForElement(".rental-card").TextContent;
        text.Should().Contain("Do zapłaty za wynajem: 0,00 zł").And.Contain("Dopłata za uszkodzenia: 45,00 zł");
        text.Should().NotContain("Depozyt zatrzymany").And.NotContain("Opłacono w całości");
    }

    private static MyRentalDto CreateHourlyRental() => new()
    {
        Id = Guid.NewGuid(),
        TenantId = Guid.NewGuid(),
        TenantName = "Rent Spot Kraków",
        PickupAddress = "Długa 1",
        PickupCity = "Kraków",
        TenantPhoneNumber = "500 600 700",
        TenantEmail = "kontakt@rent.example",
        OpeningHours = "Pon.–Pt. 09:00–18:00",
        CustomerName = "Jan Kowalski",
        StartDateUtc = new DateTime(2026, 7, 14, 8, 0, 0, DateTimeKind.Utc),
        EndDateUtc = new DateTime(2026, 7, 14, 12, 0, 0, DateTimeKind.Utc),
        RentalType = RentalTypeDto.Hourly,
        HoursRented = 4,
        TotalAmount = 500m,
        DepositAmount = 125m,
        PaymentStatus = "DepositPaid",
        PaymentMethod = "Online",
        PaidAtUtc = new DateTime(2026, 7, 10, 10, 0, 0, DateTimeKind.Utc),
        Status = "Confirmed",
        Items =
        [
            new MyRentalItemDto
            {
                RentalItemId = Guid.NewGuid(),
                ProductId = Guid.NewGuid(),
                ProductName = "Narty PRO",
                Quantity = 2,
                DailyPrice = 100m,
                HourlyPrice = 25m,
                TotalPrice = 200m
            }
        ]
    };
}
