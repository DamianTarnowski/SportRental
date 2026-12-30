using Bunit;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor;
using MudBlazor.Extensions;
using MudBlazor.Services;
using SportRental.Shared.Components;

namespace SportRental.Client.Tests.Pages;

public sealed class PhoneInputTests : AsyncBunitContext
{
    public PhoneInputTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddMudServices();
        Render<MudPopoverProvider>();
    }

    [Fact]
    public void PhoneInput_TracksLateValuesAndClearingTheCustomerWithoutDuplicatingThePrefix()
    {
        var phone = Render<PhoneInput>(p => p.Add(c => c.Label, "Numer telefonu"));
        phone.Render(p => p.Add(c => c.Value, "+48600700800"));
        var field = phone.Find(".phone-fields input[inputmode=tel]");
        field.GetAttribute("value").Should().Be("600700800");
        field.GetAttribute("autocomplete").Should().Be("tel");
        phone.Render(p => p.Add(c => c.Value, "+12025550134"));
        phone.Find(".phone-fields input[inputmode=tel]").GetAttribute("value").Should().Be("2025550134");
        phone.Render(p => p.Add(c => c.Value, string.Empty));
        phone.Find(".phone-fields input[inputmode=tel]").GetAttribute("value").Should().BeNullOrEmpty();
    }

    [Fact]
    public async Task PhoneInput_HandlesAnInternationalPasteAndKeepsIncompleteTextEditable()
    {
        string? number = null;
        var phone = Render<PhoneInput>(p => p.Add(c => c.ValueChanged, (string? value) => number = value));
        var input = phone.Find("input[inputmode=tel]");
        await input.InputAsync(new Microsoft.AspNetCore.Components.ChangeEventArgs { Value = "+49" });
        number.Should().Be("+49");
        await input.InputAsync(new Microsoft.AspNetCore.Components.ChangeEventArgs { Value = "+1 202 555 0134" });
        number.Should().Be("+12025550134");
        phone.Render(p => p.Add(c => c.Value, number));
        phone.Find("input[inputmode=tel]").GetAttribute("value").Should().Be("2025550134");
        phone.FindComponent<MudSelect<SportRental.Shared.Services.CountryCode>>()
            .Instance.GetState(s => s.Value)!.IsoCode.Should().Be("US");
        await input.InputAsync(new Microsoft.AspNetCore.Components.ChangeEventArgs { Value = "" });
        number.Should().BeNull();
    }
}
