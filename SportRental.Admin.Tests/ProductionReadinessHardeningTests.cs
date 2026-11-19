using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using SportRental.Admin.Health;
using SportRental.Admin.Services.Operations;
using Xunit;

namespace SportRental.Admin.Tests;

public sealed class ProductionReadinessHardeningTests
{
    [Fact]
    public void ConfigureDataProtection_FailsClosedInProduction_WhenDirectoryCannotBeCreatedOrWritten_AndPersistsWhenValid()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"sr-dp-hardening-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);

        try
        {
            // Plik na ścieżce katalogu blokuje Directory.CreateDirectory / zapis zarówno na Windows, jak i na Linuxie.
            var blockingFile = Path.Combine(tempRoot, "not-a-directory");
            File.WriteAllText(blockingFile, "block");
            var unwritablePath = Path.Combine(blockingFile, "dpkeys");

            var invalidConfig = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["DataProtection:KeysDirectory"] = unwritablePath
                })
                .Build();

            // Production: fail-closed (nie wolno spaść po cichu do ulotnych kluczy in-memory).
            var prodServices = new ServiceCollection();
            var prodAction = () => Program.ConfigureDataProtection(
                prodServices,
                invalidConfig,
                new StubHostEnvironment(Environments.Production));

            prodAction.Should().Throw<InvalidOperationException>()
                .WithMessage("*DataProtection*Production*");

            // Development: bezpieczny fallback bez wywalenia środowiska lokalnego.
            var devServices = new ServiceCollection();
            var devResolved = Program.ConfigureDataProtection(
                devServices,
                invalidConfig,
                new StubHostEnvironment(Environments.Development));
            devResolved.Should().BeEmpty();

            // Poprawny, zapisywalny katalog w Production przechodzi walidację zapisu i rejestruje DataProtection.
            var validDir = Path.Combine(tempRoot, "dpkeys-ok");
            var validConfig = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["DataProtection:KeysDirectory"] = validDir
                })
                .Build();

            var validServices = new ServiceCollection();
            var resolved = Program.ConfigureDataProtection(
                validServices,
                validConfig,
                new StubHostEnvironment(Environments.Production));

            resolved.Should().Be(validDir);
            Directory.Exists(validDir).Should().BeTrue();
            Directory.GetFiles(validDir, ".write-probe-*").Should().BeEmpty("plik sondy zapisu musi zostać posprzątany");
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public void ConfigureKeyVault_FailsClosedInProduction_WhenConfiguredVaultFails_AndFallsBackInDevelopment()
    {
        var prodConfig = new ConfigurationManager();
        prodConfig.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["KeyVault:Url"] = "https://example-vault.vault.azure.net/"
        });

        var prodAction = () => Program.ConfigureKeyVault(
            prodConfig,
            new ServiceCollection(),
            new StubHostEnvironment(Environments.Production),
            _ => throw new InvalidOperationException("simulated managed identity outage"));

        prodAction.Should().Throw<InvalidOperationException>()
            .WithMessage("*Azure Key Vault*Production*");

        // Niepoprawny schemat HTTP w Production również musi zostać odrzucony.
        var httpConfig = new ConfigurationManager();
        httpConfig.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["KeyVault:Url"] = "http://example-vault.vault.azure.net/"
        });
        var httpAction = () => Program.ConfigureKeyVault(
            httpConfig,
            new ServiceCollection(),
            new StubHostEnvironment(Environments.Production),
            _ => { });
        httpAction.Should().Throw<InvalidOperationException>();

        // Development: ostrzeżenie i kontynuacja na lokalnej konfiguracji.
        var devConfig = new ConfigurationManager();
        devConfig.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["KeyVault:Url"] = "https://example-vault.vault.azure.net/"
        });
        var devAction = () => Program.ConfigureKeyVault(
            devConfig,
            new ServiceCollection(),
            new StubHostEnvironment(Environments.Development),
            _ => throw new InvalidOperationException("no local az login"));
        devAction.Should().NotThrow();

        // Testing: loader nigdy nie jest wywoływany nawet przy ustawionym KeyVault:Url.
        var loaderInvoked = false;
        Program.ConfigureKeyVault(
            devConfig,
            new ServiceCollection(),
            new StubHostEnvironment("Testing"),
            _ => loaderInvoked = true);
        loaderInvoked.Should().BeFalse();
    }

    [Fact]
    public void BuildContentSecurityPolicy_EnforcesStrictDirectives_IncludesConfiguredOrigins_AndUpgradesInsecureRequestsOnlyInProduction()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Storage:AzureBlob:PublicBaseUrl"] = "https://cdn.example-rental.pl/media",
                ["OpenAI:Endpoint"] = "https://ai-gw.example-rental.pl/openai/v1",
                ["OpenAI:RealtimeEndpoint"] = "https://voice.example-rental.pl/realtime"
            })
            .Build();

        var prodCsp = Program.BuildContentSecurityPolicy(config, new StubHostEnvironment(Environments.Production));

        prodCsp.Should().Contain("default-src 'self'");
        prodCsp.Should().Contain("object-src 'none'");
        prodCsp.Should().Contain("frame-ancestors 'none'");
        prodCsp.Should().Contain("base-uri 'self'");
        prodCsp.Should().Contain("script-src 'self' 'unsafe-inline' 'wasm-unsafe-eval'");
        prodCsp.Should().Contain("https://cdn.example-rental.pl");
        prodCsp.Should().Contain("https://ai-gw.example-rental.pl");
        prodCsp.Should().Contain("https://voice.example-rental.pl");
        prodCsp.Should().Contain("form-action 'self' https://checkout.stripe.com https://accounts.google.com");
        prodCsp.Should().Contain("upgrade-insecure-requests");
        prodCsp.Should().NotContain(" ws:", "produkcja dopuszcza wyłącznie szyfrowane WebSockets (wss:)");

        var testingCsp = Program.BuildContentSecurityPolicy(config, new StubHostEnvironment("Testing"));
        testingCsp.Should().Contain(" ws: wss:");
        testingCsp.Should().NotContain("upgrade-insecure-requests");
    }

    [Fact]
    public void ProductionReadinessAudit_FlagsIncompleteLegalTestStripeAndMismatchedRedirects_WithoutLeakingSecrets_AndPassesWhenComplete()
    {
        const string secretSentinel = "super_secret_sentinel_value_99";
        var incompleteConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["App:CanonicalHost"] = "rentspot.example.pl",
                ["Stripe:SecretKey"] = "sk_test_" + secretSentinel,
                ["Stripe:PublishableKey"] = "pk_test_unit_dummy",
                ["Stripe:SuccessUrl"] = "https://legacy-host.azurewebsites.net/checkout/success",
                ["Stripe:CancelUrl"] = "https://legacy-host.azurewebsites.net/checkout/cancel",
                ["Email:Smtp:Enabled"] = "false",
                ["Sms:Provider"] = "Console"
            })
            .Build();

        var incompleteReport = ProductionReadinessAudit.Evaluate(
            incompleteConfig,
            new StubHostEnvironment(Environments.Production));

        incompleteReport.IsReadyForCommercialTraffic.Should().BeFalse();
        incompleteReport.StripeMode.Should().Be("test");
        incompleteReport.LegalOperatorComplete.Should().BeFalse();

        var codes = incompleteReport.Findings.Select(f => f.Code).ToList();
        codes.Should().Contain([
            "legal.operator.incomplete",
            "stripe.test_mode",
            "stripe.webhook_secret.missing",
            "stripe.redirect_host_mismatch",
            "email.smtp.disabled",
            "sms.provider.console"
        ]);

        // Żaden komunikat diagnostyczny nie może zawierać wartości sekretu.
        string.Join("\n", incompleteReport.Findings.Select(f => f.Message))
            .Should().NotContain(secretSentinel);

        var completeConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Legal:OperatorName"] = "RentSpot Sp. z o.o.",
                ["Legal:OperatorAddress"] = "ul. Przykładowa 10, 00-001 Warszawa",
                ["Legal:OperatorNip"] = "5252000000",
                ["Legal:OperatorEmail"] = "kontakt@example.pl",
                ["Legal:OperatorPhone"] = "+48 22 000 00 00",
                ["App:PublicBaseUrl"] = "https://rentspot.example.pl",
                ["App:CanonicalHost"] = "rentspot.example.pl",
                ["Stripe:SecretKey"] = "sk_live_unit_dummy",
                ["Stripe:PublishableKey"] = "pk_live_unit_dummy",
                ["Stripe:WebhookSecret"] = "whsec_unit_dummy",
                ["Email:Smtp:Enabled"] = "true",
                ["Email:Smtp:Host"] = "smtp.example.pl",
                ["Sms:Provider"] = "SmsApi",
                ["OTEL_EXPORTER_OTLP_ENDPOINT"] = "https://otel.example.pl"
            })
            .Build();

        var completeReport = ProductionReadinessAudit.Evaluate(
            completeConfig,
            new StubHostEnvironment(Environments.Production));

        completeReport.IsReadyForCommercialTraffic.Should().BeTrue();
        completeReport.StripeMode.Should().Be("live");
        completeReport.LegalOperatorComplete.Should().BeTrue();
        completeReport.TelemetryConfigured.Should().BeTrue();
        completeReport.Findings.Should().BeEmpty();
    }

    [Fact]
    public async Task ProductionReadinessHealthCheck_ReturnsDegradedInProductionWhenIncomplete_AndHealthyWhenCompleteOrNonProduction()
    {
        var incompleteConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Email:Smtp:Enabled"] = "false",
                ["Sms:Provider"] = "Console"
            })
            .Build();

        var testingCheck = new ProductionReadinessHealthCheck(incompleteConfig, new StubHostEnvironment("Testing"));
        (await testingCheck.CheckHealthAsync(new HealthCheckContext())).Status.Should().Be(HealthStatus.Healthy);

        var prodIncompleteCheck = new ProductionReadinessHealthCheck(incompleteConfig, new StubHostEnvironment(Environments.Production));
        var prodDegraded = await prodIncompleteCheck.CheckHealthAsync(new HealthCheckContext());
        prodDegraded.Status.Should().Be(HealthStatus.Degraded);
        prodDegraded.Description.Should().Contain("legal.operator.incomplete");

        var completeConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Legal:OperatorName"] = "RentSpot Sp. z o.o.",
                ["Legal:OperatorAddress"] = "ul. Przykładowa 10, 00-001 Warszawa",
                ["Legal:OperatorNip"] = "5252000000",
                ["Legal:OperatorEmail"] = "kontakt@example.pl",
                ["Legal:OperatorPhone"] = "+48 22 000 00 00",
                ["App:PublicBaseUrl"] = "https://rentspot.example.pl",
                ["App:CanonicalHost"] = "rentspot.example.pl",
                ["Stripe:SecretKey"] = "sk_live_unit_dummy",
                ["Stripe:PublishableKey"] = "pk_live_unit_dummy",
                ["Stripe:WebhookSecret"] = "whsec_unit_dummy",
                ["Email:Smtp:Enabled"] = "true",
                ["Email:Smtp:Host"] = "smtp.example.pl",
                ["Sms:Provider"] = "SmsApi"
            })
            .Build();

        var prodHealthyCheck = new ProductionReadinessHealthCheck(completeConfig, new StubHostEnvironment(Environments.Production));
        (await prodHealthyCheck.CheckHealthAsync(new HealthCheckContext())).Status.Should().Be(HealthStatus.Healthy);
    }

    private sealed class StubHostEnvironment(string environmentName) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = environmentName;
        public string ApplicationName { get; set; } = "SportRental";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
