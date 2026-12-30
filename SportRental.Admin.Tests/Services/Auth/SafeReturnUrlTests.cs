using AwesomeAssertions;
using SportRental.Admin.Services.Auth;

namespace SportRental.Admin.Tests.Services.Auth;

public sealed class SafeReturnUrlTests
{
    [Theory]
    [InlineData("/products?category=Narty", "/products?category=Narty")]
    [InlineData("/home", "/home")]
    [InlineData("~/dashboard", "/dashboard")]
    [InlineData("dashboard", "/dashboard")]
    public void ResolveLocal_AllowsWellFormedLocalPaths(string input, string expected)
    {
        SafeReturnUrl.ResolveLocal(input).Should().Be(expected);
    }

    [Theory]
    [InlineData("//evil.example")]
    [InlineData("https://evil.example")]
    [InlineData("\\\\evil.example")]
    [InlineData("/%2Fevil.example")]
    [InlineData("/%5Cevil.example")]
    [InlineData("/ok\r\nLocation: https://evil.example")]
    public void ResolveLocal_RejectsExternalOrAmbiguousPaths(string input)
    {
        SafeReturnUrl.ResolveLocal(input, "/safe").Should().Be("/safe");
    }

    [Theory]
    [InlineData("/products", "/products")]
    [InlineData("/home?view=map", "/home?view=map")]
    [InlineData("/_client/products?category=Narty", "/products?category=Narty")]
    [InlineData("/_CLIENT?view=map", "/home?view=map")]
    [InlineData("/dashboard", SafeReturnUrl.ClientFallback)]
    [InlineData("/admin/rentals", SafeReturnUrl.ClientFallback)]
    [InlineData("/_client-evil", SafeReturnUrl.ClientFallback)]
    [InlineData("//evil.example", SafeReturnUrl.ClientFallback)]
    public void ResolveClient_RequiresClientPathBoundary(string input, string expected)
    {
        SafeReturnUrl.ResolveClient(input).Should().Be(expected);
    }
}
