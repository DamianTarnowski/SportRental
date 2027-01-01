using Bunit;
using AwesomeAssertions;
using Microsoft.AspNetCore.Components;
using MudBlazor;
using MudBlazor.Services;
using SportRental.Client.Components;

namespace SportRental.Client.Tests.Components;

public sealed class ReviewScoreSliderTests : AsyncBunitContext
{
    [Fact]
    public async Task Slider_SyncsFromParameterAndInvokesValueChanged()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddMudServices();
        var notifiedValue = -1;

        var cut = Render<ReviewScoreSlider>(parameters => parameters
            .Add(component => component.Label, "Stan sprzętu")
            .Add(component => component.Value, 6)
            .Add(component => component.ValueChanged,
                EventCallback.Factory.Create<int?>(this, val => notifiedValue = val ?? -1)));

        cut.Markup.Should().Contain("Stan sprzętu");
        cut.Markup.Should().Contain("6 / 10");

        cut.Render(parameters => parameters
            .Add(component => component.Label, "Stan sprzętu")
            .Add(component => component.Value, 9)
            .Add(component => component.ValueChanged,
                EventCallback.Factory.Create<int?>(this, val => notifiedValue = val ?? -1)));

        cut.Markup.Should().Contain("9 / 10");

        var slider = cut.FindComponent<MudSlider<int>>();
        await cut.InvokeAsync(() => slider.Instance.ValueChanged.InvokeAsync(4));

        notifiedValue.Should().Be(4);
        cut.Markup.Should().Contain("4 / 10");

        // Bez oceny suwak ma być widoczny i nie może udawać, że ktoś dał 0.
        var empty = Render<ReviewScoreSlider>(parameters => parameters.Add(component => component.Label, "Cena"));
        empty.Markup.Should().Contain("przesuń, żeby ocenić").And.NotContain("/ 10");
        empty.FindComponent<MudSlider<int>>().Instance.Color.Should().Be(Color.Primary);
    }
}
