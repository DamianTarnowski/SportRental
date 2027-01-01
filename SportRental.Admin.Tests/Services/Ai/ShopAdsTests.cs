using AwesomeAssertions;
using SportRental.Admin.Services.Ai;
using SportRental.Admin.Services.Visibility;

namespace SportRental.Admin.Tests.Services.Ai;

public sealed class ShopAdsTests
{
    private static readonly PublicShop Shop = new()
    {
        Id = Guid.NewGuid(), Name = "Fala Sport", SearchVisible = true, City = "Wicie", ShippingPrice = 15m, ReviewCount = 2, ReviewAverage = 9.5,
        Gear = [Item("SUP Aqua Marina", "Deski SUP", 80m), Item("SUP Fanatic", "Deski SUP", 120m), Item("Skuter wodny", "Skutery", 1_200m), Item("Kajak", "Kajaki", 0m)],
        Goods = [Item("Wosk Swix PS7", "Woski", 45m)]
    };
    private static readonly string Facts = ShopAds.Facts(Shop)!;

    [Fact]
    public void ModelKnowsOnlyRealPricesOfTheShop()
    {
        Facts.Should().Contain("Deski SUP: od 80 zł za dzień").And.Contain("wysyłka za 15 zł").And.Contain("Wosk Swix PS7: 45 zł");
        Facts.Should().NotContain("Kajak", "sprzęt bez ceny nie nadaje się do reklamy").And.NotContain("9,5", "dwie opinie to za mało, żeby się nimi chwalić");
        ShopAds.Facts(new() { Id = Guid.NewGuid(), Name = "Pusty", SearchVisible = true }).Should().BeNull();
    }

    [Theory]
    [InlineData("SUP w Wiciu od 80 zł za dzień", true)]
    [InlineData("Skuter wodny od 1200 zł", true)]
    [InlineData("SUP w Wiciu od 60 zł za dzień", false)]
    [InlineData("Najlepsze deski SUP w Wiciu", false)]
    [InlineData("Deski SUP w Wiciu!", false)]
    [InlineData("Wypożyczalnia desek SUP nad morzem", false)]
    [InlineData("", false)]
    public void HeadlineReadyToPasteIsShortTrueAndCalm(string headline, bool good)
    {
        var payload = Payload(headline);

        ShopAds.Good(payload, Facts)!.Headlines.Contains(headline).Should().Be(good);
        ShopAds.Check(payload, Facts).Should().HaveCount(good ? 0 : 1);
    }

    [Fact]
    public void TooFewGoodTextsAreNotAnAd()
    {
        ShopAds.Good(Payload("SUP w Wiciu") with { Chatgpt = [new("Deska SUP na weekend", "Od 80 zł za dzień w Wiciu."), new("Deska SUP", "Od 1 zł za dzień")] }, Facts).Should().BeNull();
        ShopAds.Good(null, Facts).Should().BeNull();
        ShopAds.Check(new(), Facts).Should().ContainSingle().Which.Message.Should().StartWith("za mało");
    }

    private static ShopAdPayload Payload(string headline) => new()
    {
        Chatgpt = [new("Deska SUP na weekend", "Wypożycz od 80 zł za dzień w Wiciu."), new("Skuter wodny w Wiciu", "Wybierz termin i zarezerwuj przez internet.")],
        Moments = ["Ktoś planuje urlop nad morzem i chce spróbować SUP", "Ktoś szuka atrakcji na wodzie dla rodziny", "Ktoś pyta, gdzie pożyczyć skuter wodny"],
        Headlines = ["Deski SUP w Wiciu", "Fala Sport Wicie", "Skutery wodne w Wiciu", "Zarezerwuj deskę SUP", "Sprzęt wodny na weekend", headline],
        Descriptions = ["Wybierz termin i zarezerwuj deskę SUP przez internet.", "Deski SUP od 80 zł za dzień. Odbiór w Wiciu."]
    };

    private static ShopItem Item(string name, string category, decimal price) => new(Guid.NewGuid(), name, category, null, null, null, price, null, 1);
}
