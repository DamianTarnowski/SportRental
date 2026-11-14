using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;

namespace SportRental.Admin.Tests;

public sealed class DependencyLifetimeTests : IClassFixture<WebApplicationFactory<Program>>
{
    private readonly WebApplicationFactory<Program> _factory;

    public DependencyLifetimeTests(WebApplicationFactory<Program> factory)
    {
        _factory = factory.WithWebHostBuilder(builder => builder.UseEnvironment("Testing"));
    }

    [Fact]
    public void IdentityEmailAdapter_IsScopedWithTenantAwareSender()
    {
        using var firstScope = _factory.Services.CreateScope();
        using var secondScope = _factory.Services.CreateScope();

        var firstTenantAware = firstScope.ServiceProvider
            .GetRequiredService<SportRental.Admin.Services.Email.IEmailSender>();
        var firstIdentity = firstScope.ServiceProvider
            .GetRequiredService<Microsoft.AspNetCore.Identity.UI.Services.IEmailSender>();
        var secondIdentity = secondScope.ServiceProvider
            .GetRequiredService<Microsoft.AspNetCore.Identity.UI.Services.IEmailSender>();

        Assert.Same(firstTenantAware, firstIdentity);
        Assert.NotSame(firstIdentity, secondIdentity);
    }

    [Fact]
    public void FileStorage_InTestingWithoutAzureConnectionString_FallsBackToAppDataAndFailsClosedInProduction()
    {
        var testingStorage = _factory.Services
            .GetRequiredService<SportRental.Admin.Services.Storage.IFileStorage>();
        Assert.IsType<SportRental.Admin.Services.Storage.AppDataFileStorage>(testingStorage);

        var missingAzureBlobConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Storage:Provider"] = "AzureBlob",
                ["Storage:AzureBlob:ConnectionString"] = ""
            })
            .Build();

        var devStorage = Program.CreateFileStorage(
            missingAzureBlobConfig,
            new StubWebHostEnvironment(Environments.Development),
            _factory.Services);
        Assert.IsType<SportRental.Admin.Services.Storage.AppDataFileStorage>(devStorage);

        var prodEx = Assert.Throws<InvalidOperationException>(() =>
            Program.CreateFileStorage(
                missingAzureBlobConfig,
                new StubWebHostEnvironment(Environments.Production),
                _factory.Services));
        Assert.Contains("Storage:AzureBlob:ConnectionString", prodEx.Message, StringComparison.Ordinal);
    }

    private sealed class StubWebHostEnvironment(string environmentName) : IWebHostEnvironment
    {
        public string EnvironmentName { get; set; } = environmentName;
        public string ApplicationName { get; set; } = "SportRental";
        public string WebRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
