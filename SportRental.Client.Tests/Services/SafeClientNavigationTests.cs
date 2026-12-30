using AwesomeAssertions;
using SportRental.Client.Services;

namespace SportRental.Client.Tests.Services;

public sealed class SafeClientNavigationTests
{
    [Theory]
    [InlineData("my-rentals", "my-rentals")]
    [InlineData("products?search=narty", "products?search=narty")]
    [InlineData("/products", "home")]
    [InlineData("https://example.test", "home")]
    [InlineData("//example.test", "home")]
    [InlineData("../admin", "home")]
    [InlineData("foo\\bar", "home")]
    public void NormalizeRelativeReturnUrl_AllowsOnlyLocalClientRoutes(string input, string expected)
    {
        SafeClientNavigation.NormalizeRelativeReturnUrl(input).Should().Be(expected);
    }

    [Fact]
    public void ToBundledClientPath_PreservesSafeRequestedRouteOnUnifiedRoot()
    {
        SafeClientNavigation.ToBundledClientPath("my-rentals?status=Confirmed")
            .Should().Be("/my-rentals?status=Confirmed");
        SafeClientNavigation.ToBundledClientPath(null)
            .Should().Be("/home");
    }

    [Fact]
    public void RelativeClientRoute_ResolvesInsideUnifiedBasePath()
    {
        var hostBase = new Uri("https://app.example.test/");
        var safeRoute = SafeClientNavigation.NormalizeRelativeReturnUrl("products?search=narty");

        new Uri(hostBase, safeRoute).AbsoluteUri
            .Should().Be("https://app.example.test/products?search=narty");
    }
}
