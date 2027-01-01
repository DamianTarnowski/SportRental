using Bunit;
using Blazored.LocalStorage;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using MudBlazor;
using MudBlazor.Services;
using SportRental.Client.Components;
using SportRental.Client.Pages;
using SportRental.Client.Services;
using SportRental.Shared.Models;
using SportRental.Shared.Services;

namespace SportRental.Client.Tests.Pages;

public sealed class OvernightReviewsAndDetailsPolishTests : AsyncBunitContext
{
    public OvernightReviewsAndDetailsPolishTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddMudServices();
    }

    [Fact]
    public void ReviewsPage_RendersTenantNameItemRatingsAndOwnerReply_WhenPresentInDto()
    {
        var api = new Mock<IApiService>();
        api.Setup(x => x.GetReviewSummaryAsync())
            .ReturnsAsync(new ReviewSummaryDto
            {
                Count = 1,
                AverageQuality = 10,
                AveragePrice = 9,
                AverageService = 10,
                AverageOverall = 9.7
            });
        api.Setup(x => x.GetReviewsAsync(1, 20))
            .ReturnsAsync(
            [
                new RentalReviewDto
                {
                    Id = Guid.NewGuid(),
                    RentalId = Guid.NewGuid(),
                    TenantId = Guid.NewGuid(),
                    TenantName = "Surf & SUP Hel",
                    CustomerName = "Marek K.",
                    QualityScore = 10,
                    PriceScore = 9,
                    ServiceScore = 10,
                    AverageScore = 9.7,
                    Comment = "Sprzęt przygotowany punktualnie i w świetnym stanie.",
                    OwnerReply = "Dziękujemy za zaufanie i zapraszamy ponownie na Hel!",
                    OwnerReplyAtUtc = new DateTime(2026, 11, 17, 18, 0, 0, DateTimeKind.Utc),
                    CreatedAtUtc = new DateTime(2026, 11, 17, 15, 0, 0, DateTimeKind.Utc),
                    ItemReviews =
                    [
                        new RentalItemReviewDto
                        {
                            Id = Guid.NewGuid(),
                            RentalItemId = Guid.NewGuid(),
                            ProductId = Guid.NewGuid(),
                            ProductName = "Deska SUP Red Paddle 10'6",
                            Rating = 10,
                            Comment = "Bardzo sztywna na fali."
                        }
                    ]
                }
            ]);
        Services.AddSingleton(api.Object);

        Render<MudPopoverProvider>();
        var cut = Render<Reviews>();

        cut.WaitForAssertion(() =>
        {
            cut.Find("[data-testid='review-tenant-name']").TextContent.Should().Contain("Surf & SUP Hel");
            cut.Find("[data-testid='review-item-ratings']").TextContent.Should().Contain("Deska SUP Red Paddle 10'6: 10/10");
            cut.Find("[data-testid='review-item-ratings']").TextContent.Should().Contain("Bardzo sztywna na fali.");
            cut.Find("[data-testid='review-owner-reply']").TextContent.Should().Contain("Odpowiedź wypożyczalni (Surf & SUP Hel)");
            cut.Find("[data-testid='review-owner-reply']").TextContent.Should().Contain("Dziękujemy za zaufanie i zapraszamy ponownie na Hel!");
        });
    }

    [Fact]
    public void RentalDetails_DisplaysDiscountAndVoucherBreakdownInPaymentCardAndItemsFooter()
    {
        var rentalId = Guid.NewGuid();
        var api = new Mock<IApiService>();
        api.Setup(x => x.GetRentalSelectionAsync(It.Is<Guid[]>(ids => ids.Length == 1 && ids[0] == rentalId), null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                new MyRentalDto
                {
                    Id = rentalId,
                    TenantId = Guid.NewGuid(),
                    TenantName = "Bike Rental Kraków",
                    Status = "Confirmed",
                    PaymentStatus = "VoucherPaid",
                    StartDateUtc = DateTime.UtcNow.AddDays(2),
                    EndDateUtc = DateTime.UtcNow.AddDays(4),
                    TotalAmount = 360m,
                    PaidAmount = 150m,
                    DiscountAmount = 40m,
                    AppliedDiscountCode = "ROWER10",
                    VoucherAmount = 150m,
                    AppliedVoucherCode = "VCH-KRAKOW-150",
                    DepositAmount = 120m,
                    Items =
                    [
                        new MyRentalItemDto
                        {
                            RentalItemId = Guid.NewGuid(),
                            ProductId = Guid.NewGuid(),
                            ProductName = "Rower Gravel Trek Checkpoint",
                            Quantity = 1,
                            DailyPrice = 200m,
                            TotalPrice = 400m
                        }
                    ]
                }
            ]);
        Services.AddSingleton(api.Object);

        Render<MudPopoverProvider>();
        var cut = Render<RentalDetails>(p => p.Add(x => x.Id, rentalId));

        cut.WaitForAssertion(() =>
        {
            cut.Find("[data-testid='rental-details-discount']").TextContent.Should().Contain("ROWER10");
            cut.Find("[data-testid='rental-details-voucher']").TextContent.Should().Contain("VCH-KRAKOW-150");
            cut.Markup.Should().Contain("Suma pozycji:");
            cut.Markup.Should().Contain("Suma po rabacie:");
        });
    }

    [Fact]
    public void ContactPage_ExcludesBlankZeroProductShells_WhileKeepingContactableTenants()
    {
        var realTenantId = Guid.NewGuid();
        var blankTenantId = Guid.NewGuid();
        var api = new Mock<IApiService>();
        api.Setup(x => x.GetTenantLocationsAsync()).ReturnsAsync(
        [
            new TenantLocationDto
            {
                TenantId = realTenantId,
                TenantName = "Surf & SUP Hel",
                Email = "kontakt@surfhel.rentspot.invalid",
                ProductCount = 0
            },
            new TenantLocationDto
            {
                TenantId = blankTenantId,
                TenantName = "AaaPustaWypozyczalnia",
                ProductCount = 0
            }
        ]);
        Services.AddSingleton(api.Object);

        var localStorage = new Mock<ILocalStorageService>();
        Services.AddSingleton(new TenantService(
            new HttpClient { BaseAddress = new Uri("http://localhost/") },
            localStorage.Object));

        Render<MudPopoverProvider>();
        var cut = Render<Contact>();

        cut.WaitForAssertion(() =>
        {
            var selectText = cut.Find("#tenant").TextContent;
            selectText.Should().Contain("Surf & SUP Hel");
            selectText.Should().NotContain("AaaPustaWypozyczalnia");
        });
    }

    [Fact]
    public async Task ReviewDialog_PreservesZeroOutOfTenEquipmentRating_AndBlocksCommentWithoutExplicitRating()
    {
        CreateRentalReviewRequest? captured = null;
        var api = new Mock<IApiService>();
        api.Setup(x => x.PostRentalReviewAsync(It.IsAny<CreateRentalReviewRequest>()))
            .Callback<CreateRentalReviewRequest>(req => captured = req)
            .ReturnsAsync(new RentalReviewDto { Id = Guid.NewGuid() });
        Services.AddSingleton(api.Object);

        var dialogProvider = Render<MudDialogProvider>();
        Render<MudPopoverProvider>();

        var itemId = Guid.NewGuid();
        var parameters = new DialogParameters
        {
            [nameof(ReviewDialog.RentalId)] = Guid.NewGuid(),
            [nameof(ReviewDialog.Items)] = new List<MyRentalItemDto>
            {
                new()
                {
                    RentalItemId = itemId,
                    ProductId = Guid.NewGuid(),
                    ProductName = "Wiosło Carbon",
                    Quantity = 1,
                    DailyPrice = 30m,
                    TotalPrice = 60m
                }
            }
        };

        await Services.GetRequiredService<IDialogService>()
            .ShowAsync<ReviewDialog>("Oceń wypożyczenie", parameters);

        // Rozwiń panel ocen sprzętu
        var expander = dialogProvider.Find(".mud-expand-panel-header");
        expander.Click();

        // 1. Wpisanie komentarza do sprzętu bez zaznaczenia checkboxa oceny blokuje wysyłkę (nie podstawia sztucznego 8/10!)
        var commentFields = dialogProvider.FindComponents<MudTextField<string>>();
        var itemCommentField = commentFields.Last();
        await dialogProvider.InvokeAsync(() => itemCommentField.Instance.ValueChanged.InvokeAsync("Pęknięte pióro wiosła."));

        var submitBtn = dialogProvider.FindAll("button").First(b => b.TextContent.Contains("Wyślij opinię", StringComparison.Ordinal));
        submitBtn.Click();
        api.Verify(x => x.PostRentalReviewAsync(It.IsAny<CreateRentalReviewRequest>()), Times.Never);

        // Bez własnych ocen klienta nic nie wychodzi, nawet z samym komentarzem.
        await dialogProvider.InvokeAsync(() => itemCommentField.Instance.ValueChanged.InvokeAsync(""));
        dialogProvider.FindAll("button").First(b => b.TextContent.Contains("Wyślij opinię", StringComparison.Ordinal)).Click();
        api.Verify(x => x.PostRentalReviewAsync(It.IsAny<CreateRentalReviewRequest>()), Times.Never);
        await dialogProvider.InvokeAsync(() => itemCommentField.Instance.ValueChanged.InvokeAsync("Pęknięte pióro wiosła."));
        foreach (var (slider, score) in dialogProvider.FindComponents<ReviewScoreSlider>().Zip([6, 7, 9]))
            await dialogProvider.InvokeAsync(() => slider.Instance.ValueChanged.InvokeAsync(score));

        // 2. Zaznaczenie "Oceń: Wiosło Carbon" i ustawienie suwaka na jawne 0/10 wysyła dokładnie Rating == 0
        var checkbox = dialogProvider.FindComponent<MudCheckBox<bool>>();
        await dialogProvider.InvokeAsync(() => checkbox.Instance.ValueChanged.InvokeAsync(true));

        var sliders = dialogProvider.FindComponents<ReviewScoreSlider>();
        var itemSlider = sliders.Last();
        await dialogProvider.InvokeAsync(() => itemSlider.Instance.ValueChanged.InvokeAsync(0));

        submitBtn = dialogProvider.FindAll("button").First(b => b.TextContent.Contains("Wyślij opinię", StringComparison.Ordinal));
        submitBtn.Click();

        dialogProvider.WaitForAssertion(() =>
        {
            captured.Should().NotBeNull();
            (captured!.QualityScore, captured.PriceScore, captured.ServiceScore).Should().Be((6, 7, 9));
            captured.ItemReviews.Should().ContainSingle();
            captured.ItemReviews[0].RentalItemId.Should().Be(itemId);
            captured.ItemReviews[0].Rating.Should().Be(0);
            captured.ItemReviews[0].Comment.Should().Be("Pęknięte pióro wiosła.");
        });
    }
}
