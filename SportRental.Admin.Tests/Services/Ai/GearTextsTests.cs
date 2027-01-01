using AwesomeAssertions;
using SportRental.Admin.Services.Ai;

namespace SportRental.Admin.Tests.Services.Ai;

public sealed class GearTextsTests
{
    private static readonly GearTexts.Gear Skis = new(Guid.NewGuid(), "Narty Atomic Redster X5 168 cm", "Narty", "Atomic", null, null);
    private static readonly GearTexts.Gear Bike = new(Guid.NewGuid(), "Rower trekkingowy", "Rowery", null, null, "28,5 cala");

    [Theory]
    [InlineData("Narty zjazdowe na przygotowane trasy, dla osób jeżdżących pewnie. Długość 168 cm sprawdzi się przy wyższym wzroście.", true)]
    [InlineData("Narty zjazdowe na przygotowane trasy, dla osób jeżdżących pewnie. Rocznik 2025, promień skrętu 14 m, po serwisie.", false)]
    [InlineData("Dobre narty.", false)]
    [InlineData(null, false)]
    public void TextWithANumberTheShopNeverGaveIsRejected(string? text, bool good)
    {
        var payload = new GearTextPayload { Items = [new() { No = 1, Text = text }] };

        GearTexts.Good(payload, [Skis]).Should().HaveCount(good ? 1 : 0);
        GearTexts.Check(payload, [Skis]).Should().HaveCount(good ? 0 : 1);
    }

    [Fact]
    public void OneBadTextLeavesTheOthersAndNumbersMayComeFromTheOldDescription()
    {
        var payload = new GearTextPayload
        {
            Items =
            [
                new() { No = 2, Text = "Rower trekkingowy na dłuższe wycieczki po asfalcie i drogach szutrowych. Koła 28.5 cala dobrze toczą się po równym." },
                new() { No = 9, Text = "Opis pozycji, której nie było na liście, więc nie ma go do czego przypisać w ofercie." }
            ]
        };

        GearTexts.Good(payload, [Skis, Bike]).Should().ContainSingle().Which.Should().Match<GearText>(t => t.ProductId == Bike.Id && t.Before == "28,5 cala");
        GearTexts.Check(payload, [Skis, Bike]).Should().ContainSingle().Which.Message.Should().StartWith("Pozycja 1");
        GearTexts.Good(null, [Skis]).Should().BeEmpty();
    }
}
