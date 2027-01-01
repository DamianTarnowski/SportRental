using AwesomeAssertions;
using Bunit;
using Microsoft.AspNetCore.Components;
using MudBlazor;
using MudBlazor.Services;
using SportRental.Shared.Components;
using SportRental.Shared.Formatting;

namespace SportRental.Client.Tests.Components;

public sealed class NumberFieldTests : AsyncBunitContext
{
    public NumberFieldTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddMudServices();
    }

    [Theory]
    [InlineData("15,50", 15.50)]
    [InlineData("15.50", 15.50)]
    [InlineData(" 1 200,50 zł", 1200.50)]
    [InlineData("1.200,50", 1200.50)]
    [InlineData("1,200.50", 1200.50)]
    [InlineData("-5", -5.0)]
    [InlineData("1.200.300,50", 1200300.50)]
    [InlineData("15,50.", null)]
    [InlineData("15.50 zł,", null)]
    [InlineData("1.5,00", null)]
    [InlineData("12a", null)]
    [InlineData("1,2,3", null)]
    [InlineData(",", null)]
    [InlineData("", null)]
    public void NumberMeansWhatThePersonSees(string text, double? expected) =>
        PolishNumber.Read(text).Should().Be((decimal?)expected);

    [Theory]
    [InlineData("15.50", 15.50, null)]
    [InlineData("15,5", 15.50, null)]
    [InlineData("-5", 20, "Liczba nie może być ujemna")]
    [InlineData("abc", 20, "Wpisz liczbę, np. 49,90")]
    [InlineData("1.200", 20, "Wpisz 1200 albo 1,20")]
    [InlineData("0.125", 0.125, null, "0,13")]
    public async Task WrongPriceStaysVisibleAndDoesNotReplaceTheOldOne(string text, double value, string? problem, string shown = "15,50")
    {
        decimal? price = 20m;
        var field = Render<NumberField<decimal?>>(p => p.Add(f => f.Value, price).Add(f => f.Min, 0m).Add(f => f.Format, "0.00")
            .Add(f => f.Culture, System.Globalization.CultureInfo.GetCultureInfo("pl-PL"))
            .Add(f => f.ValueChanged, EventCallback.Factory.Create<decimal?>(this, v => price = v)));

        await field.Find("input").ChangeAsync(text);
        await field.Find("input").BlurAsync();

        price.Should().Be((decimal)value);
        field.Instance.HasErrors.Should().Be(problem is not null);
        if (problem is not null)
        {
            field.Markup.Should().Contain(problem);
            field.Find("input").GetAttribute("value").Should().Be(text, "osoba ma widzieć, co poprawić");
        }
        else
        {
            field.Find("input").GetAttribute("value").Should().Be(shown);
        }
    }

    [Fact]
    public void MoneyHasACommaAndCoordinatesKeepTheDot()
    {
        Render<NumberField<decimal>>(p => p.Add(f => f.Value, 6.50m)).Find("input").GetAttribute("value").Should().Be("6,50");
        Render<NumberField<double?>>(p => p.Add(f => f.Value, 49.2992)).Find("input").GetAttribute("value").Should().Be("49.2992");
    }

    [Fact]
    public async Task FormRefusesToSaveWhileAnyNumberIsUnreadable()
    {
        decimal? price = 20m;
        var form = Render<NumberCheck>(p => p.AddChildContent<NumberField<decimal?>>(f => f.Add(x => x.Label, "Cena dla klienta").Add(x => x.Value, price)
            .Add(x => x.ValueChanged, EventCallback.Factory.Create<decimal?>(this, v => price = v))));
        form.Instance.Problem.Should().BeNull();

        await form.Find("input").ChangeAsync("12o");
        form.Instance.Problem.Should().Be("Cena dla klienta: wpisz liczbę, np. 49,90.");
        price.Should().Be(20m);

        await form.Find("input").ChangeAsync("12");
        form.Instance.Problem.Should().BeNull();
        price.Should().Be(12m);
    }

    [Theory]
    [InlineData("2,5")]
    [InlineData("2.5")]
    [InlineData("1.000")]
    public async Task HalfAPieceIsNotTwentyFive(string text)
    {
        var stock = 7;
        var field = Render<NumberField<int>>(p => p.Add(f => f.Value, stock).Add(f => f.Min, 0)
            .Add(f => f.ValueChanged, EventCallback.Factory.Create<int>(this, v => stock = v)));

        await field.Find("input").ChangeAsync(text);
        stock.Should().Be(7);
        field.Markup.Should().Contain("Wpisz liczbę całkowitą");

        await field.Find("input").ChangeAsync("3");
        stock.Should().Be(3);
        field.Instance.HasErrors.Should().BeFalse();
    }
}
