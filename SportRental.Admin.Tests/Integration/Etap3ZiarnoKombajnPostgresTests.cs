using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using FluentAssertions;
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
        root.GetProperty("sdk").GetString().Should().StartWith("0.1.0-dev.551");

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

    private static string MintOwnerToken(Guid userId, Guid tenantId)
    {
        var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(TestSigningKey));
        var creds = new SigningCredentials(key, SecurityAlgorithms.HmacSha256);
        var claims = new[]
        {
            new Claim(ClaimTypes.NameIdentifier, userId.ToString()),
            new Claim(ClaimTypes.Email, "owner@etap3.test"),
            new Claim(ClaimTypes.Name, "owner@etap3.test"),
            new Claim(ClaimTypes.Role, RoleNames.Owner),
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
