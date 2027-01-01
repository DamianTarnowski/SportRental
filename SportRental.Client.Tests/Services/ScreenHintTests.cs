using AwesomeAssertions;
using SportRental.Client.Services;

namespace SportRental.Client.Tests.Services;

public sealed class ScreenHintTests
{
    private const string Pixel = "Mozilla/5.0 (Linux; Android 10; K) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/140.0.0.0 Mobile Safari/537.36";

    [Theory]
    [InlineData("?1", Pixel, true)]
    [InlineData("?0", Pixel, false)]
    [InlineData(null, Pixel, true)]
    [InlineData(null, "Mozilla/5.0 (iPhone; CPU iPhone OS 18_5 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/18.5 Mobile/15E148 Safari/604.1", true)]
    [InlineData(null, "Mozilla/5.0 (Linux; Android 6.0.1; Nexus 5X Build/MMB29P) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/140.0.0.0 Mobile Safari/537.36 (compatible; Googlebot/2.1; +http://www.google.com/bot.html)", true)]
    [InlineData(null, "Mozilla/5.0 (iPad; CPU OS 15_0 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/15.0 Mobile/15E148 Safari/604.1", false)]
    [InlineData(null, "Mozilla/5.0 (Windows NT 10.0; Win64; x64; rv:140.0) Gecko/20100101 Firefox/140.0", false)]
    [InlineData(null, null, false)]
    public void PhoneIsRecognisedFromTheHeadersOfTheFirstRequest(string? mobile, string? userAgent, bool phone) =>
        ScreenHint.IsPhone(mobile, userAgent).Should().Be(phone);
}
