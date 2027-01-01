using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using SportRental.Admin.Services.Visibility;
using SportRental.Shared.Services;

namespace SportRental.Admin.Tests.Services;

public sealed class ShopPageRulesTests
{
    private static readonly Guid Shop = new("b7d412fa-3c5e-4d19-9a20-6f1e8c2d7a45");

    [Theory]
    [InlineData("FALA SPORT", "Wicie", "wypozyczalnie/fala-sport-wicie-b7d412fa")]
    [InlineData("Żółw & Łódź, Łódź", "Łódź", "wypozyczalnie/zolw-lodz-lodz-b7d412fa")]
    [InlineData("  ", null, "wypozyczalnie/b7d412fa")]
    [InlineData("日本", "Gdańsk", "wypozyczalnie/gdansk-b7d412fa")]
    public void ShopAddressIsReadableAndKeepsTheKey(string name, string? city, string path)
    {
        ShopLink.Path(Shop, name, city).Should().Be(path);
        ShopLink.Key(path.Split('/')[1]).Should().Be("b7d412fa");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("abc")]
    [InlineData("sklep-bez-klucza")]
    [InlineData("sklepb7d412fa")]
    [InlineData("sklep-f7dd12f%")]
    public void ForeignAddressHasNoShopKey(string? slug) => ShopLink.Key(slug).Should().BeNull();

    [Theory]
    [InlineData("https://www.google.pl/", "", "", "google")]
    [InlineData("https://gemini.google.com/app", "", "", "gemini")]
    [InlineData("https://chatgpt.com/", "", "", "chatgpt")]
    [InlineData("", "?utm_source=chatgpt.com", "", "chatgpt")]
    [InlineData("https://chatgpt.com/", "?utm_source=reklama-chatgpt&utm_medium=cpc", "", "reklama-chatgpt")]
    [InlineData("https://www.google.com/", "?gclid=abc", "", "reklama-google")]
    [InlineData("https://copilot.microsoft.com/", "", "", "copilot")]
    [InlineData("https://nie-chatgpt.com/", "", "", "other")]
    [InlineData("https://rentspot.test/home", "", "", null)]
    [InlineData("https://www.google.com/", "", "Mozilla/5.0 (compatible; Googlebot/2.1)", "bot-google")]
    [InlineData("", "", "Mozilla/5.0; compatible; OAI-SearchBot/1.0", "bot-chatgpt")]
    [InlineData("", "", "Claude-User/1.0", "ai-claude")]
    [InlineData("https://www.google.com/", "", "AhrefsBot/7.0", null)]
    public void VisitSourceComesFromTheReferrerCampaignOrRobotName(string referer, string query, string agent, string? expected)
    {
        var request = new DefaultHttpContext().Request;
        request.Host = new HostString("rentspot.test");
        request.Headers.Referer = referer;
        request.Headers.UserAgent = agent.Length == 0 ? "Mozilla/5.0 (Windows NT 10.0)" : agent;
        request.QueryString = new QueryString(query);

        (SearchSources.Read(request)?.Key).Should().Be(expected);
    }

    [Fact]
    public void OpenStateFollowsSpecialDaysAndNeverGuessesMissingHours()
    {
        var shop = Example(
            week: [new(DayOfWeek.Friday, new(9, 0), new(17, 0)), new(DayOfWeek.Saturday, new(10, 0), new(14, 0))],
            special: [new(new DateOnly(2027, 1, 1), null, null, "Nowy Rok")]);

        shop.StateAt(new DateTime(2027, 1, 1, 12, 0, 0)).Should().Be((false, "Zamknięte. Otwiera jutro o 10:00"));
        shop.StateAt(new DateTime(2027, 1, 2, 12, 0, 0)).Should().Be((true, "Otwarte do 14:00"));
        shop.StateAt(new DateTime(2027, 1, 2, 9, 0, 0)).Should().Be((false, "Zamknięte. Otwiera dziś o 10:00"));
        shop.StateAt(new DateTime(2027, 1, 2, 14, 0, 0)).Should().Be((false, "Zamknięte. Otwiera 08.01 o 09:00"));
        Example(week: null, special: []).StateAt(DateTime.Now).Should().BeNull();
    }

    [Theory]
    [InlineData("Słoneczna 5, Wicie, gmina Darłowo", "Wicie", "Słoneczna 5")]
    [InlineData("Rynek 1, 31-042 Kraków", "Kraków", "Rynek 1")]
    [InlineData("Wicie", "Wicie", "Wicie")]
    [InlineData("Krakowska 7", "Kraków", "Krakowska 7")]
    public void StreetIsSeparatedFromTheRestOfAPickedAddress(string address, string city, string street) =>
        PublicShops.StreetOnly(address, city).Should().Be(street);

    private static PublicShop Example(IReadOnlyList<ShopDay>? week, IReadOnlyList<ShopSpecialDay> special) =>
        new() { Id = Shop, Name = "Narty", SearchVisible = true, Week = week, SpecialDays = special };
}
