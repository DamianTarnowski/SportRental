using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Moq;
using SportRental.Admin.Services;

namespace SportRental.Admin.Tests.Services;

public sealed class ClientAppUrlResolverTests
{
    [Fact]
    public void Resolve_ExplicitClientUrl_RemainsAuthoritative()
    {
        var configuration = CreateConfiguration(
            "https://client.example.test/customer-app/");

        var result = ClientAppUrlResolver.Resolve(
            configuration,
            "https://admin.example.test");

        Assert.Equal("https://client.example.test/customer-app", result);
    }

    [Theory]
    [InlineData("https://admin.example.test", "https://admin.example.test")]
    [InlineData("https://admin.example.test/", "https://admin.example.test")]
    public void Resolve_WithoutExplicitClientUrl_UsesUnifiedRootHost(
        string adminBaseUrl,
        string expected)
    {
        var result = ClientAppUrlResolver.Resolve(
            CreateConfiguration(clientBaseUrl: null),
            adminBaseUrl);

        Assert.Equal(expected, result);
    }

    [Fact]
    public void Resolve_WithoutAnyPublicBaseUrl_ReturnsEmpty()
    {
        var result = ClientAppUrlResolver.Resolve(
            CreateConfiguration(clientBaseUrl: null),
            adminBaseUrl: null);

        Assert.Empty(result);
    }

    [Fact]
    public void TryResolveSecurityBaseUrl_ProductionUsesConfiguredHttpsClientUrl()
    {
        var configuration = CreateConfiguration(
            "https://client.example.test/customer-app/",
            adminBaseUrl: null);

        var success = ClientAppUrlResolver.TryResolveSecurityBaseUrl(
            configuration,
            CreateEnvironment(Environments.Production),
            out var result);

        Assert.True(success);
        Assert.Equal("https://client.example.test/customer-app", result);
    }

    [Fact]
    public void TryResolveSecurityBaseUrl_ProductionUsesConfiguredUnifiedAdminRoot()
    {
        var configuration = CreateConfiguration(
            clientBaseUrl: null,
            adminBaseUrl: "https://admin.example.test/");

        var success = ClientAppUrlResolver.TryResolveSecurityBaseUrl(
            configuration,
            CreateEnvironment(Environments.Production),
            out var result);

        Assert.True(success);
        Assert.Equal("https://admin.example.test", result);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("http://client.example.test")]
    [InlineData("https://user:password@client.example.test")]
    [InlineData("https://client.example.test/?next=evil")]
    public void TryResolveSecurityBaseUrl_ProductionRejectsMissingOrUnsafeUrl(string? clientBaseUrl)
    {
        var success = ClientAppUrlResolver.TryResolveSecurityBaseUrl(
            CreateConfiguration(clientBaseUrl, adminBaseUrl: null),
            CreateEnvironment(Environments.Production),
            out var result);

        Assert.False(success);
        Assert.Empty(result);
    }

    [Fact]
    public void TryResolveSecurityBaseUrl_DevelopmentUsesUnifiedLoopbackFallback()
    {
        var success = ClientAppUrlResolver.TryResolveSecurityBaseUrl(
            CreateConfiguration(clientBaseUrl: null, adminBaseUrl: null),
            CreateEnvironment(Environments.Development),
            out var result);

        Assert.True(success);
        Assert.Equal("http://localhost:5001", result);
    }

    [Fact]
    public void TryResolveSecurityBaseUrl_ProductionFallsBackToAppBaseUrl()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["App:BaseUrl"] = "https://app.example.test/"
            })
            .Build();

        var success = ClientAppUrlResolver.TryResolveSecurityBaseUrl(
            configuration,
            CreateEnvironment(Environments.Production),
            out var result);

        Assert.True(success);
        Assert.Equal("https://app.example.test", result);
    }

    [Fact]
    public void TryResolveSecurityBaseUrl_MultiDomainAllowedHosts_PreservesTrustedRequestHostAndRejectsUntrustedHostHeader()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["App:PublicBaseUrl"] = "https://rentspot.test",
                ["App:AllowedPublicHosts"] = "rentspot.test, www.rentspot.test; legacy-app.azurewebsites.net"
            })
            .Build();
        var env = CreateEnvironment(Environments.Production);

        var wwwContext = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        wwwContext.Request.Scheme = "https";
        wwwContext.Request.Host = new Microsoft.AspNetCore.Http.HostString("www.rentspot.test");
        Assert.True(ClientAppUrlResolver.TryResolveSecurityBaseUrl(configuration, env, wwwContext, out var wwwResolved));
        Assert.Equal("https://www.rentspot.test", wwwResolved);

        var legacyContext = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        legacyContext.Request.Scheme = "https";
        legacyContext.Request.Host = new Microsoft.AspNetCore.Http.HostString("LEGACY-APP.AZUREWEBSITES.NET", 443);
        Assert.True(ClientAppUrlResolver.TryResolveSecurityBaseUrl(configuration, env, legacyContext, out var legacyResolved));
        Assert.Equal("https://legacy-app.azurewebsites.net", legacyResolved);

        var untrustedContext = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        untrustedContext.Request.Scheme = "https";
        untrustedContext.Request.Host = new Microsoft.AspNetCore.Http.HostString("evil-attacker.example");
        Assert.True(ClientAppUrlResolver.TryResolveSecurityBaseUrl(configuration, env, untrustedContext, out var untrustedResolved));
        Assert.Equal("https://rentspot.test", untrustedResolved);
    }

    [Fact]
    public void ResolveApplicationBaseUrl_SupportsUnifiedPublicBaseUrlAndCanonicalHost()
    {
        var withPublicBase = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["App:PublicBaseUrl"] = "https://rentspot.test/",
                ["App:BaseUrl"] = "https://older.example.test/"
            })
            .Build();
        Assert.Equal("https://rentspot.test", ClientAppUrlResolver.ResolveApplicationBaseUrl(withPublicBase));

        var withCanonicalOnly = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["App:CanonicalHost"] = "www.rentspot.test"
            })
            .Build();
        Assert.Equal("https://www.rentspot.test", ClientAppUrlResolver.ResolveApplicationBaseUrl(withCanonicalOnly));
    }

    [Fact]
    public void ResolveAccountSecurityLinkBaseUrl_RejectsUntrustedHostHeaderInProductionAndTesting_AndAllowsLoopbackInTesting()
    {
        var prodConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["App:PublicBaseUrl"] = "https://rentspot.test"
            })
            .Build();
        var prodEnv = CreateEnvironment(Environments.Production);
        var poisonedProdContext = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        poisonedProdContext.Request.Scheme = "https";
        poisonedProdContext.Request.Host = new Microsoft.AspNetCore.Http.HostString("evil.attacker.test");

        Assert.Equal(
            "https://rentspot.test",
            ClientAppUrlResolver.ResolveAccountSecurityLinkBaseUrl(prodConfig, prodEnv, poisonedProdContext));

        var emptyConfig = new ConfigurationBuilder().Build();
        var testingEnv = CreateEnvironment("Testing");

        var loopbackTestingContext = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        loopbackTestingContext.Request.Scheme = "http";
        loopbackTestingContext.Request.Host = new Microsoft.AspNetCore.Http.HostString("127.0.0.1", 51234);
        Assert.Equal(
            "http://127.0.0.1:51234",
            ClientAppUrlResolver.ResolveAccountSecurityLinkBaseUrl(emptyConfig, testingEnv, loopbackTestingContext));

        var poisonedTestingContext = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        poisonedTestingContext.Request.Scheme = "https";
        poisonedTestingContext.Request.Host = new Microsoft.AspNetCore.Http.HostString("evil.attacker.test");
        Assert.Equal(
            "http://localhost:5001",
            ClientAppUrlResolver.ResolveAccountSecurityLinkBaseUrl(emptyConfig, testingEnv, poisonedTestingContext));

        // Fail-closed w Production: brak zaufanego HTTPS (albo niezweryfikowany http://) musi rzucić wyjątek zamiast emitować localhost/http.
        Assert.Throws<InvalidOperationException>(() =>
            ClientAppUrlResolver.ResolveAccountSecurityLinkBaseUrl(emptyConfig, prodEnv, poisonedProdContext));

        var insecureProdConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["App:PublicBaseUrl"] = "http://rentspot.test"
            })
            .Build();
        Assert.Throws<InvalidOperationException>(() =>
            ClientAppUrlResolver.ResolveAccountSecurityLinkBaseUrl(insecureProdConfig, prodEnv, poisonedProdContext));
    }

    private static IConfiguration CreateConfiguration(string? clientBaseUrl, string? adminBaseUrl = null)
    {
        return new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ClientApp:PublicBaseUrl"] = clientBaseUrl,
                ["Admin:PublicBaseUrl"] = adminBaseUrl
            })
            .Build();
    }

    private static IHostEnvironment CreateEnvironment(string name)
    {
        var environment = new Mock<IHostEnvironment>();
        environment.SetupGet(candidate => candidate.EnvironmentName).Returns(name);
        return environment.Object;
    }
}
