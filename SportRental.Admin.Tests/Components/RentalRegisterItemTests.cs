using Bunit;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor.Services;
using SportRental.Admin.Components.Shared;
using SportRental.Infrastructure.Domain;
using SportRental.Shared.Formatting;

namespace SportRental.Admin.Tests.Components;

public sealed class RentalRegisterItemTests : AsyncBunitContext
{
    private static readonly DateTime Now = new(2027, 1, 15, 8, 30, 0, DateTimeKind.Utc);

    public RentalRegisterItemTests()
    {
        Services.AddMudServices();
        JSInterop.Mode = JSRuntimeMode.Loose;
    }

    [Fact]
    public void OpenDamageAboveTheRentalFeeShowsTheActualBalanceEvenWhenRentalIsFree()
    {
        var rental = Create();
        rental.Status = RentalStatus.Completed;
        rental.ReturnedAtUtc = Now;
        rental.PaidAmount = 100m;
        rental.PaymentStatus = "Paid";
        rental.DamageCharge = 170m;
        rental.DepositPaidAtUtc = Now.AddDays(-1);
        rental.DepositAmount = 30m;
        rental.ReturnDepositRefund = 10m;
        var card = RenderCard(rental);
        card.Find(".order-summary strong").TextContent.Should().Be("Wynajem 100,00 zł");
        card.Find(".due").TextContent.Should().Be("Do zapłaty 150,00 zł");

        rental.TotalAmount = rental.PaidAmount = 0m;
        card.Render(p => p.Add(c => c.Rental, rental));
        card.Find(".due").TextContent.Should().Be("Do zapłaty 150,00 zł");
        card.FindAll(".settled").Should().BeEmpty();
    }

    [Fact]
    public void CountdownUsesTheQueryTimeAndDetailsFollowOnlyChangesInBookingOrFocus()
    {
        var rental = Create();
        var card = RenderCard(rental);
        var countdown = card.Find(".time-left").TextContent;
        countdown.Should().Be(TimeRemaining.Format(rental.EndDateUtc, Now));
        card.FindAll(".rs-stage-bar").Should().BeEmpty();
        card.Render(p => p.Add(c => c.Focused, true));
        card.FindAll(".rs-stage").Should().HaveCount(5);
        card.Find("button.details-toggle").Click();
        card.Render(p => p.Add(c => c.Focused, true));
        card.FindAll(".rs-stage-bar").Should().BeEmpty();
        card.Find("button.details-toggle").Click();

        var next = Create();
        next.EndDateUtc = Now.AddHours(-2);
        card.Render(p => p.Add(c => c.Rental, next).Add(c => c.Focused, false));
        card.FindAll(".rs-stage-bar").Should().BeEmpty();
        card.Find(".order-state").TextContent.Should().Be("Po terminie");
        card.Find(".time-left").TextContent.Should().Be(TimeRemaining.Format(next.EndDateUtc, Now));
    }

    private IRenderedComponent<RentalRegisterItem> RenderCard(Rental rental) =>
        Render<RentalRegisterItem>(p => p.Add(c => c.Rental, rental).Add(c => c.MeasuredAtUtc, Now)
            .Add(c => c.Status, "Aktywny").Add(c => c.Equipment, "Narty"));

    private static Rental Create() => new()
    {
        Id = Guid.NewGuid(), Status = RentalStatus.Active, TotalAmount = 100m,
        StartDateUtc = Now.AddDays(-2), IssuedAtUtc = Now.AddDays(-2), EndDateUtc = Now.AddHours(3)
    };
}
