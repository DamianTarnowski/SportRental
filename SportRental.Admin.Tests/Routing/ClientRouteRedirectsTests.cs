using Microsoft.AspNetCore.Http;
using SportRental.Admin.Routing;

namespace SportRental.Admin.Tests.Routing;

public sealed class ClientRouteRedirectsTests
{
    [Theory]
    [InlineData(null, "", "/home")]
    [InlineData("", "?tenantId=abc", "/home?tenantId=abc")]
    [InlineData("products", "", "/products")]
    [InlineData("products/11111111-1111-1111-1111-111111111111", "?tenantId=abc&page=2", "/products/11111111-1111-1111-1111-111111111111?tenantId=abc&page=2")]
    [InlineData("checkout/cancel", "?session_id=cs_test", "/checkout/cancel?session_id=cs_test")]
    [InlineData("my-rentals/22222222-2222-2222-2222-222222222222", "", "/my-rentals/22222222-2222-2222-2222-222222222222")]
    [InlineData("/evil.example", "", "/home")]
    [InlineData("https://evil.example", "", "/home")]
    public void BuildUnifiedClientLocation_MapsLegacyClientPrefixToUnifiedRoutesSafely(
        string? rest,
        string query,
        string expected)
    {
        var result = ClientRouteRedirects.BuildUnifiedClientLocation(
            rest,
            new QueryString(query));

        Assert.Equal(expected, result);
        Assert.StartsWith("/", result, StringComparison.Ordinal);
        Assert.False(result.StartsWith("//", StringComparison.Ordinal));
    }
}
