using Bunit;
using Blazored.LocalStorage;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using MudBlazor;
using MudBlazor.Services;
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
        api.Setup(x => x.GetMyRentalsAsync(null, null, null, null))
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
}
