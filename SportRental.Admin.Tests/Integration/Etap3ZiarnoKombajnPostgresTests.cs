using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Kombajn.AI;
using Kombajn.AspNetCore;
using Kombajn.EntityFrameworkCore;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using SportRental.Admin.Services.Ai;
using SportRental.Admin.Services.Chat;
using SportRental.Admin.Tests.Integration.Infrastructure;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;
using SportRental.Shared.Identity;
using Xunit;
using Ziarno;

namespace SportRental.Admin.Tests.Integration;

[Collection("postgres")]
[Trait("Category", "KombajnIntegration")]
public sealed class Etap3ZiarnoKombajnPostgresTests(PostgresFixture pg)
{
    private const string TestSigningKey = "integration-test-jwt-signing-key-minimum-32-bytes-long-2026!";

    [Fact]
    public async Task Health_ReturnsKombajnPayloadWithPostgresCheck_AndQaEndpointsReturn404OutsideQaMode()
    {
        await pg.ResetDataAsync();

        await using var factory = new Etap3PostgresWebAppFactory(pg.ConnectionString);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://127.0.0.1"),
            AllowAutoRedirect = false
        });

        var healthResp = await client.GetAsync("/health");
        healthResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var healthRaw = await healthResp.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(healthRaw);
        var root = doc.RootElement;

        root.GetProperty("status").GetString().Should().Be("healthy");
        root.GetProperty("service").GetString().Should().Be("sportrental");
        root.GetProperty("qaMode").GetBoolean().Should().BeFalse();
        root.GetProperty("qaProtocol").GetInt32().Should().Be(1);
        root.GetProperty("sdk").GetString().Should().StartWith("0.1.0-dev.560");

        var capabilities = root.GetProperty("capabilities")
            .EnumerateArray()
            .Select(e => e.GetString())
            .ToList();
        capabilities.Should().Contain(["health", "traceparent"]);

        root.GetProperty("checks")
            .GetProperty("database")
            .GetProperty("status")
            .GetString()
            .Should()
            .Be("healthy");

        var readyResp = await client.GetAsync("/health/ready");
        readyResp.StatusCode.Should().Be(HttpStatusCode.OK);

        foreach (var qaPath in new[]
                 {
                     "/kombajn/qa/errors",
                     "/kombajn/qa/clock",
                     "/kombajn/qa/screens",
                     "/kombajn/qa/ai-calls"
                 })
        {
            var qaResp = await client.GetAsync(qaPath);
            qaResp.StatusCode.Should().Be(HttpStatusCode.NotFound, $"path {qaPath} must be 404 when QaMode is false");
        }

        var rootResp = await client.GetAsync("/terms");
        rootResp.Headers.TryGetValues("Permissions-Policy", out var policyValues).Should().BeTrue();
        string.Join(",", policyValues!).Should().Contain("camera=(self)").And.Contain("microphone=(self)");
    }

    [Fact]
    public async Task KombajnErrorStore_PersistsHandledExceptionToPostgresWithPiiMasking()
    {
        await pg.ResetDataAsync();

        await using var factory = new Etap3PostgresWebAppFactory(pg.ConnectionString);
        var reporter = factory.Services.GetRequiredService<KombajnErrorReporter>();
        var registry = factory.Services.GetRequiredService<KombajnErrorRegistry>();
        var store = factory.Services.GetRequiredService<IKombajnErrorStore>();
        var dbFactory = factory.Services.GetRequiredService<IDbContextFactory<ApplicationDbContext>>();

        const string syntheticWhere = "Etap3.Rentals.ContractWrite";
        var syntheticEx = new InvalidOperationException("Błąd zapisu umowy dla klienta jan.kowalski@example.test w wypożyczalni");
        try
        {
            reporter.ReportHandled(syntheticEx, syntheticWhere);

            await registry.FlushAsync(TimeSpan.FromSeconds(10));

            var records = await store.ReadAsync(reporter.CurrentAttribution.RunId, null, 0, 50, CancellationToken.None);
            records.Should().ContainSingle(r => r.Route == syntheticWhere);
            var stored = records.Single(r => r.Route == syntheticWhere);
            stored.Kind.Should().Be(KombajnErrorKinds.Handled);
            stored.Route.Should().Be(syntheticWhere);
            stored.ExceptionType.Should().Contain(nameof(InvalidOperationException));
            stored.Message.Should().NotContain("jan.kowalski@example.test");

            await using var db = await dbFactory.CreateDbContextAsync();
            var dbRows = await db.Set<KombajnErrorOccurrence>()
                .AsNoTracking()
                .Where(x => x.Route == syntheticWhere)
                .ToListAsync();
            dbRows.Should().ContainSingle();
        }
        finally
        {
            await using var cleanupDb = await dbFactory.CreateDbContextAsync();
            await cleanupDb.Set<KombajnErrorOccurrence>()
                .Where(x => x.Route == syntheticWhere)
                .ExecuteDeleteAsync();
        }
    }

    [Fact]
    public async Task KombajnAiUsageBridge_RecordsGpt6UsageInLedgerWithZeroViolations_AndMapsAllTokenSources()
    {
        await pg.ResetDataAsync();

        await using var factory = new Etap3PostgresWebAppFactory(pg.ConnectionString);
        var sink = factory.Services.GetRequiredService<ILlmUsageSink>();
        sink.Should().BeOfType<KombajnAiUsageBridge>();
        var ledger = factory.Services.GetRequiredService<KombajnAiLedger>();

        var solRecord = new LlmUsageRecord
        {
            Task = SportRentalZiarnoConfiguration.ChatPrimaryTask,
            Operation = "chat",
            Provider = SportRentalZiarnoConfiguration.OpenAiProviderName,
            Model = OpenAiChatService.PrimaryModel,
            ProviderModelId = OpenAiChatService.PrimaryModel,
            Success = true,
            InputTokens = 420,
            OutputTokens = 115,
            CachedInputTokens = 100,
            ReasoningTokens = 25,
            TokenSource = UsageTokenSource.Provider,
            Duration = TimeSpan.FromMilliseconds(310),
            Timestamp = DateTimeOffset.UtcNow
        };

        var lunaRecord = new LlmUsageRecord
        {
            Task = SportRentalZiarnoConfiguration.ChatFastTask,
            Operation = "chat",
            Provider = SportRentalZiarnoConfiguration.OpenAiProviderName,
            Model = OpenAiChatService.FastModel,
            ProviderModelId = OpenAiChatService.FastModel,
            Success = true,
            InputTokens = 180,
            OutputTokens = 60,
            TokenSource = UsageTokenSource.Provider,
            Duration = TimeSpan.FromMilliseconds(140),
            Timestamp = DateTimeOffset.UtcNow
        };

        await sink.RecordAsync(solRecord, CancellationToken.None);
        await sink.RecordAsync(lunaRecord, CancellationToken.None);

        var summary = ledger.GetSummary(null);
        summary.ExternalCalls.Should().Be(2);
        summary.CompletedCalls.Should().Be(2);
        summary.PolicyViolationCalls.Should().Be(0);
        summary.InputTokens.Should().Be(600);
        summary.OutputTokens.Should().Be(175);

        var calls = ledger.GetCalls(null, 10, 0);
        calls.Should().HaveCount(2);
        calls.Should().OnlyContain(c =>
            c.Source == KombajnAiLedger.SourceExternal &&
            c.UsageKnown &&
            c.Violations.Count == 0);

        var abandonedMapped = KombajnAiUsageBridge.Map(new LlmUsageRecord
        {
            Task = SportRentalZiarnoConfiguration.ChatPrimaryTask,
            Operation = "abandoned",
            Provider = "sportrental-openai",
            Model = OpenAiChatService.PrimaryModel,
            Success = false,
            Error = null,
            TokenSource = UsageTokenSource.Estimate
        });
        abandonedMapped.Outcome.Should().Be(KombajnAiExternalOutcome.Cancelled);
        abandonedMapped.UsageSource.Should().Be(KombajnAiUsageSource.Estimated);

        var failedMapped = KombajnAiUsageBridge.Map(new LlmUsageRecord
        {
            Task = SportRentalZiarnoConfiguration.ChatPrimaryTask,
            Operation = "chat",
            Provider = "sportrental-openai",
            Model = OpenAiChatService.PrimaryModel,
            Success = false,
            Error = LlmErrorKind.RateLimited,
            TokenSource = UsageTokenSource.Unknown
        });
        failedMapped.Outcome.Should().Be(KombajnAiExternalOutcome.Failed);
        failedMapped.UsageSource.Should().Be(KombajnAiUsageSource.Unknown);

        KombajnAiModelRules.IsRetiredModel(OpenAiChatService.PrimaryModel).Should().BeFalse();
        KombajnAiModelRules.IsRetiredModel(OpenAiChatService.FastModel).Should().BeFalse();
        KombajnAiModelRules.IsRetiredModel("gpt-5.4").Should().BeTrue();
        KombajnAiModelRules.IsRetiredModel("gpt-4o").Should().BeTrue();
    }

    [Fact]
    public async Task UnconfiguredAiHost_ResolvesAllZiarnoServices_AndRealtimeSessionFailsClosedWith503()
    {
        await pg.ResetDataAsync();

        var tenantId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        await using (var seedDb = pg.CreateDbContext())
        {
            seedDb.Tenants.Add(new Tenant
            {
                Id = tenantId,
                Name = "Wypożyczalnia Testowa Etap 3",
                AiWriteMode = AiWriteMode.Suggest
            });
            await seedDb.SaveChangesAsync();
        }

        await using var factory = new Etap3PostgresWebAppFactory(pg.ConnectionString);

        using (var scope = factory.Services.CreateScope())
        {
            var ziarno = scope.ServiceProvider.GetRequiredService<IZiarno>();
            ziarno.Route(SportRentalZiarnoConfiguration.ChatPrimaryTask)
                .Candidates.Single().ModelId.Should().Be(OpenAiChatService.PrimaryModel);

            var chatService = scope.ServiceProvider.GetRequiredService<OpenAiChatService>();
            chatService.IsAvailable.Should().BeFalse();

            var productAssistant = scope.ServiceProvider.GetRequiredService<IProductAiAssistant>();
            var act = () => productAssistant.GenerateFromImagesAsync(
                [(new byte[] { 0xFF, 0xD8, 0xFF }, "image/jpeg")],
                "test");
            await act.Should().ThrowAsync<InvalidOperationException>()
                .WithMessage("*nie jest skonfigurowany*");
        }

        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://127.0.0.1"),
            AllowAutoRedirect = false
        });
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", MintOwnerToken(userId, tenantId));

        var rtResp = await client.PostAsync("/api/realtime/session", new StringContent("{}", Encoding.UTF8, "application/json"));
        rtResp.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
    }

    [Fact]
    public async Task ChatAndRealtimeEndpoints_EnforceStaffRoles_AndBlockDemoTenantFromExternalAiCalls()
    {
        await pg.ResetDataAsync();

        var normalTenantId = Guid.NewGuid();
        var demoTenantId = Guid.NewGuid();
        await using (var seedDb = pg.CreateDbContext())
        {
            seedDb.Tenants.AddRange(
                new Tenant { Id = normalTenantId, Name = "Normalna Wypożyczalnia", IsDemo = false },
                new Tenant { Id = demoTenantId, Name = "Piaskownica Demo", IsDemo = true });
            await seedDb.SaveChangesAsync();
        }

        await using var factory = new Etap3PostgresWebAppFactory(pg.ConnectionString);

        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://127.0.0.1"),
            AllowAutoRedirect = false
        });

        // 1. Zwykły klient marketplace (rola Client) NIE może wywołać asystenta administracyjnego (/api/chat/send -> 403 Forbidden)
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            MintRoleToken(Guid.NewGuid(), normalTenantId, RoleNames.Client, "client@etap4.test"));

        var clientChatResp = await client.PostAsync(
            "/api/chat/send",
            new StringContent("{\"message\":\"Pokaż przychód wypożyczalni\"}", Encoding.UTF8, "application/json"));
        clientChatResp.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        var clientRtResp = await client.PostAsync(
            "/api/realtime/session",
            new StringContent("{}", Encoding.UTF8, "application/json"));
        clientRtResp.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        // 2. Owner tenanta demonstracyjnego (IsDemo = true) dostaje blokadę piaskownicy bez wywołania zewnętrznego LLM
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            MintRoleToken(Guid.NewGuid(), demoTenantId, RoleNames.Owner, "demo-owner@etap4.test"));

        var demoChatResp = await client.PostAsync(
            "/api/chat/send",
            new StringContent("{\"message\":\"Jak działa ta strona?\"}", Encoding.UTF8, "application/json"));
        demoChatResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var demoChatBody = await demoChatResp.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(demoChatBody);
        doc.RootElement.GetProperty("error").GetString().Should().Be("demo_sandbox_disabled");
    }

    [Fact]
    public async Task ReviewRequestService_SkipsDemoTenants_AndSendsOnlyForRealTenants()
    {
        await pg.ResetDataAsync();

        var realTenantId = Guid.NewGuid();
        var demoTenantId = Guid.NewGuid();
        var realCustomerId = Guid.NewGuid();
        var demoCustomerId = Guid.NewGuid();
        var realRentalId = Guid.NewGuid();
        var demoRentalId = Guid.NewGuid();
        var returnedAt = DateTime.UtcNow.AddHours(-30);

        await using (var seedDb = pg.CreateDbContext())
        {
            seedDb.Tenants.AddRange(
                new Tenant { Id = realTenantId, Name = "Prawdziwa Wypożyczalnia", IsDemo = false },
                new Tenant { Id = demoTenantId, Name = "Demo Wypożyczalnia", IsDemo = true });
            seedDb.Customers.AddRange(
                new Customer { Id = realCustomerId, TenantId = realTenantId, FullName = "Jan Prawdziwy", Email = "jan.real@example.test" },
                new Customer { Id = demoCustomerId, TenantId = demoTenantId, FullName = "Jan Demo", Email = "jan.demo@example.test" });
            seedDb.Rentals.AddRange(
                new Rental
                {
                    Id = realRentalId,
                    TenantId = realTenantId,
                    CustomerId = realCustomerId,
                    StartDateUtc = returnedAt.AddDays(-2),
                    EndDateUtc = returnedAt,
                    IssuedAtUtc = returnedAt.AddDays(-2),
                    ReturnedAtUtc = returnedAt,
                    Status = RentalStatus.Completed
                },
                new Rental
                {
                    Id = demoRentalId,
                    TenantId = demoTenantId,
                    CustomerId = demoCustomerId,
                    StartDateUtc = returnedAt.AddDays(-2),
                    EndDateUtc = returnedAt,
                    IssuedAtUtc = returnedAt.AddDays(-2),
                    ReturnedAtUtc = returnedAt,
                    Status = RentalStatus.Completed
                });
            await seedDb.SaveChangesAsync();
        }

        await using var factory = new Etap3PostgresWebAppFactory(pg.ConnectionString);
        var protectorProvider = factory.Services.GetRequiredService<Microsoft.AspNetCore.DataProtection.IDataProtectionProvider>();
        var surveyTokenService = factory.Services.GetRequiredService<SportRental.Admin.Services.IReviewSurveyTokenService>();
        var service = new SportRental.Admin.Services.Email.ReviewRequestService(
            factory.Services.GetRequiredService<IServiceScopeFactory>(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<SportRental.Admin.Services.Email.ReviewRequestService>.Instance);

        var recordingSender = new RecordingEmailSender();
        await using (var processDb = pg.CreateDbContext())
        {
            processDb.EnableSystemCrossTenantAccess();
            await service.ProcessAsync(
                processDb,
                recordingSender,
                protectorProvider,
                surveyTokenService,
                "https://admin.rentspot.test",
                "https://rentspot.test");
        }

        recordingSender.SentRecipients.Should().ContainSingle()
            .Which.Should().Be("jan.real@example.test");
        recordingSender.SentRecipients.Should().NotContain("jan.demo@example.test");

        await using (var verifyDb = pg.CreateDbContext())
        {
            (await verifyDb.Rentals.IgnoreQueryFilters().SingleAsync(r => r.Id == realRentalId)).ReviewRequestCount.Should().Be(1);
            (await verifyDb.Rentals.IgnoreQueryFilters().SingleAsync(r => r.Id == demoRentalId)).ReviewRequestCount.Should().Be(0);
        }
    }

    private static string MintOwnerToken(Guid userId, Guid tenantId) =>
        MintRoleToken(userId, tenantId, RoleNames.Owner, "owner@etap3.test");

    private static string MintRoleToken(Guid userId, Guid tenantId, string role, string email)
    {
        var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(TestSigningKey));
        var creds = new SigningCredentials(key, SecurityAlgorithms.HmacSha256);
        var claims = new[]
        {
            new Claim(ClaimTypes.NameIdentifier, userId.ToString()),
            new Claim(ClaimTypes.Email, email),
            new Claim(ClaimTypes.Name, email),
            new Claim(ClaimTypes.Role, role),
            new Claim("tenant-id", tenantId.ToString())
        };

        var token = new JwtSecurityToken(
            issuer: "SportRental",
            audience: "SportRental.Client",
            claims: claims,
            expires: DateTime.UtcNow.AddMinutes(15),
            signingCredentials: creds);

        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    private sealed class RecordingEmailSender : SportRental.Admin.Services.Email.IEmailSender
    {
        public List<string> SentRecipients { get; } = new();

        public Task SendEmailAsync(string email, string subject, string htmlMessage)
        {
            SentRecipients.Add(email);
            return Task.CompletedTask;
        }

        public Task SendEmailWithAttachmentAsync(string email, string subject, string htmlMessage, string? attachmentPath = null) =>
            SendEmailAsync(email, subject, htmlMessage);

        public Task SendRentalContractAsync(string email, string customerName, byte[] contractPdf) =>
            SendEmailAsync(email, "contract", string.Empty);

        public Task SendReminderAsync(string email, string customerName, string reminderText, SportRental.Admin.Services.Email.ReturnReminder? about = null) =>
            SendEmailAsync(email, "reminder", reminderText);

        public Task SendReturnThankYouAsync(string email, string customerName, string? reviewUrl, string? optOutUrl, string? companyName) =>
            SendEmailAsync(email, "thank-you", string.Empty);
    }

    private sealed class Etap3PostgresWebAppFactory(string connectionString) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Testing");
            builder.ConfigureAppConfiguration((_, config) =>
            {
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:DefaultConnection"] = connectionString,
                    ["Kombajn:RunId"] = "etap3-isolated-run",
                    ["Kombajn:QaMode"] = "false",
                    ["Jwt:SigningKey"] = TestSigningKey,
                    ["Jwt:Issuer"] = "SportRental",
                    ["Jwt:Audience"] = "SportRental.Client",
                    ["Email:Smtp:Enabled"] = "false",
                    ["Sms:Provider"] = "Console",
                    ["BackgroundServices:Enabled"] = "false",
                    ["OpenAI:Endpoint"] = "",
                    ["OpenAI:ApiKey"] = "",
                    ["OpenAI:RealtimeEndpoint"] = "",
                    ["OpenAI:RealtimeApiKey"] = "",
                    ["Legal:OperatorName"] = "RentSpot Operator Test Sp. z o.o.",
                    ["Legal:OperatorAddress"] = "ul. Testowa 1, 00-001 Warszawa",
                    ["Legal:OperatorNip"] = "PL5250000000",
                    ["Legal:OperatorEmail"] = "kontakt@rentspot.example.test",
                    ["Legal:OperatorPhone"] = "+48 22 000 00 00",
                    ["Legal:PrivacyEmail"] = "iod@rentspot.example.test"
                });
            });
        }
    }
}
