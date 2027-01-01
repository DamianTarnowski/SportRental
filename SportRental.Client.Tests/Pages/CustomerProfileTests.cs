using System.Net;
using System.Security.Claims;
using Bunit;
using AwesomeAssertions;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using MudBlazor.Services;
using SportRental.Client.Pages;
using SportRental.Client.Services;
using SportRental.Shared.Models;
using SportRental.Shared.Services;

namespace SportRental.Client.Tests.Pages;

public sealed class CustomerProfileTests : AsyncBunitContext
{
    private readonly Mock<IApiService> _api = new();
    private readonly Mock<ICustomerSessionService> _session = new();
    private readonly CustomerDto _customer = new()
    {
        Id = Guid.NewGuid(), FullName = "Joanna Testowa", Email = "test@example.test",
        PhoneNumber = "+48500600700", Address = "Leśna 3", CompanyName = "Firma Testowa", Nip = "5252248481"
    };

    public CustomerProfileTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddMudServices();
        Services.AddSingleton(_api.Object);
        Services.AddSingleton(_session.Object);
        var user = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim("customer-id", _customer.Id.ToString()), new Claim(ClaimTypes.Email, _customer.Email)], "customer"));
        var provider = new Mock<AuthenticationStateProvider>();
        provider.Setup(p => p.GetAuthenticationStateAsync()).ReturnsAsync(new AuthenticationState(user));
        Services.AddSingleton(provider.Object);
        Services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        Services.AddSingleton(new HttpClient { BaseAddress = new Uri("http://localhost/") });
        Services.AddSingleton<AuthService>();
        _api.Setup(a => a.GetCustomerAsync(_customer.Id)).ReturnsAsync(_customer);
    }

    [Fact]
    public void ReadFailure_OffersARetryWithoutShowingAForeignCachedProfile()
    {
        _api.SetupSequence(a => a.GetCustomerAsync(_customer.Id))
            .ThrowsAsync(new HttpRequestException("offline")).ReturnsAsync(_customer);
        _session.Setup(s => s.GetCustomerAsync()).ReturnsAsync(new CustomerDto { FullName = "Poprzednie konto" });
        var page = Render<Profile>();
        page.WaitForElement("[role=alert]");
        page.Markup.Should().NotContain("Poprzednie konto").And.NotContain("Brak zalogowanego użytkownika");
        page.Find(".profile-state button").Click();
        page.WaitForElement("#fullName").GetAttribute("value").Should().Be(_customer.FullName);
        _api.Verify(a => a.GetCustomerAsync(_customer.Id), Times.Exactly(2));
    }

    [Fact]
    public void SignedInPersonWithoutABookingIsNotAskedToSignInAgain()
    {
        _api.Setup(a => a.GetCustomerAsync(_customer.Id)).ReturnsAsync((CustomerDto?)null);

        var page = Render<Profile>();

        var empty = page.WaitForElement("[data-testid=profile-empty]");
        empty.TextContent.Should().Contain("Nie masz jeszcze żadnej rezerwacji");
        empty.QuerySelector("a")!.GetAttribute("href").Should().Be("products");
        page.FindAll("[data-testid=rental-sign-in]").Should().BeEmpty();
    }

    [Fact]
    public void IncompletePhone_NeverWritesAndDiscardRestoresAllTheOriginalValues()
    {
        var page = Render<Profile>();
        page.WaitForElement("#phone").Change("123");
        page.Find("#address").Change("Nowy adres");
        page.Find("form").Submit();
        page.WaitForAssertion(() => page.Markup.Should().Contain("Sprawdź numer telefonu i kierunkowy kraju."));
        _api.Verify(a => a.UpdateCustomerAsync(It.IsAny<Guid>(), It.IsAny<CreateCustomerRequest>()), Times.Never);
        page.Find(".save-buttons .profile-link").Click();
        page.WaitForAssertion(() =>
        {
            page.Find("#phone").GetAttribute("value").Should().Be(_customer.PhoneNumber);
            page.FindComponent<Microsoft.AspNetCore.Components.Forms.InputTextArea>().Instance.Value.Should().Be(_customer.Address);
            page.FindAll(".validation-message").Should().BeEmpty();
        });
        _api.Verify(a => a.GetCustomerAsync(_customer.Id), Times.Once);
    }

    [Fact]
    public async Task SavingUsesOriginalValuesAndBlocksRepeatedSubmissionsUntilTheServerReplies()
    {
        var pending = new TaskCompletionSource<CustomerDto?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _api.Setup(a => a.UpdateCustomerAsync(_customer.Id, It.IsAny<CreateCustomerRequest>())).Returns(pending.Task);
        var page = Render<Profile>();
        page.WaitForElement("#phone").Change("501 202 303");
        page.Find("#companyNip").Change("PL 526 104 08 28");
        var save = page.Find("form").SubmitAsync();

        page.WaitForAssertion(() => page.FindAll("fieldset").Should().OnlyContain(f => f.HasAttribute("disabled")));
        page.Find(".profile-save-btn").HasAttribute("disabled").Should().BeTrue();
        await page.Find("form").SubmitAsync();
        _api.Verify(a => a.UpdateCustomerAsync(_customer.Id, It.Is<CreateCustomerRequest>(r =>
            r.ExpectedProfile == CustomerProfileSnapshot.From(_customer) && r.PhoneNumber == "+48501202303" &&
            r.Nip == "5261040828" && !r.KeepInvoiceDetails)), Times.Once);

        var confirmed = new CustomerDto
        {
            Id = _customer.Id, FullName = _customer.FullName, PhoneNumber = "+48501202303",
            Email = _customer.Email, Nip = "5261040828", CompanyName = _customer.CompanyName
        };
        pending.SetResult(confirmed);
        await save;
        page.Find(".profile-response.saved").TextContent.Should().Contain("Dane zostały zapisane");
        page.Find("#companyNip").GetAttribute("value").Should().Be(confirmed.Nip);
        _session.Verify(s => s.SetCustomerAsync(confirmed), Times.Once);
        page.Find("#fullName").Change("Joanna Po Zmianie");
        page.WaitForAssertion(() => page.FindAll(".profile-response.saved").Should().BeEmpty());
    }

    [Fact]
    public async Task Conflict_LeavesTypedDataAvailableUntilTheUserRequestsCurrentValues()
    {
        _api.Setup(a => a.UpdateCustomerAsync(_customer.Id, It.IsAny<CreateCustomerRequest>()))
            .ThrowsAsync(new HttpRequestException("Conflict", null, HttpStatusCode.Conflict));
        var page = Render<Profile>();
        page.WaitForElement("#fullName").Change("Joanna W Edycji");
        await page.Find("form").SubmitAsync();
        page.Find("#fullName").GetAttribute("value").Should().Be("Joanna W Edycji");
        page.Find(".profile-response.problem").TextContent.Should().Contain("w innym oknie");
        page.Find(".profile-save-btn").HasAttribute("disabled").Should().BeTrue();

        _customer.FullName = "Joanna Aktualna";
        await page.Find(".profile-response button").ClickAsync();
        page.Find("#fullName").GetAttribute("value").Should().Be(_customer.FullName);
        page.Find(".profile-save-btn").HasAttribute("disabled").Should().BeFalse();
        _api.Verify(a => a.UpdateCustomerAsync(_customer.Id, It.IsAny<CreateCustomerRequest>()), Times.Once);
    }
}
