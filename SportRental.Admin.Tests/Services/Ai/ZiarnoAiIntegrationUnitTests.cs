using System.Text.Json;
using AwesomeAssertions;
using Kombajn.AI;
using Kombajn.AspNetCore;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SportRental.Admin.Services.Ai;
using SportRental.Admin.Services.Chat;
using Ziarno;
using Ziarno.Testing;
using AiChatMessage = Microsoft.Extensions.AI.ChatMessage;

namespace SportRental.Admin.Tests.Services.Ai;

public sealed class ZiarnoAiIntegrationUnitTests
{
    [Fact]
    public void MissingConfiguration_DisablesAvailabilityWithoutThrowing()
    {
        var availability = CreateAvailability(new Dictionary<string, string?>());

        availability.IsConfigured.Should().BeFalse();
        availability.IsRealtimeConfigured.Should().BeFalse();
    }

    [Fact]
    public void InvalidEndpointScheme_DisablesAvailabilityFailClosed()
    {
        var availability = CreateAvailability(new Dictionary<string, string?>
        {
            ["OpenAI:Endpoint"] = "ftp://invalid.example.test",
            ["OpenAI:ApiKey"] = "synthetic-key"
        });

        availability.IsConfigured.Should().BeFalse();
        availability.IsRealtimeConfigured.Should().BeFalse();
    }

    [Fact]
    public void ValidConfiguration_RegistersZiarnoRoutesWithCurrentGpt6ModelsAndNullTemperature()
    {
        var configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            ["OpenAI:Endpoint"] = "https://example.openai.azure.com/",
            ["OpenAI:ApiKey"] = "test-only-key",
            ["OpenAI:TextDeployment"] = "gpt-6.1-sol-eu",
            ["OpenAI:RealtimeDeployment"] = "gpt-realtime-2.1"
        });

        using var provider = BuildServiceProvider(configuration);
        var availability = provider.GetRequiredService<ZiarnoAiAvailability>();
        var ziarno = provider.GetRequiredService<IZiarno>();

        availability.IsConfigured.Should().BeTrue();
        availability.IsRealtimeConfigured.Should().BeTrue();

        var primaryRoute = ziarno.Route(SportRentalZiarnoConfiguration.ChatPrimaryTask);
        primaryRoute.Candidates.Should().ContainSingle();
        primaryRoute.Candidates[0].ModelId.Should().Be(OpenAiChatService.PrimaryModel);
        primaryRoute.Candidates[0].Temperature.Should().BeNull();
        primaryRoute.Residency.Should().Be("eu");

        var fastRoute = ziarno.Route(SportRentalZiarnoConfiguration.ChatFastTask);
        fastRoute.Candidates.Should().ContainSingle();
        fastRoute.Candidates[0].ModelId.Should().Be(OpenAiChatService.FastModel);
        fastRoute.Candidates[0].Temperature.Should().BeNull();
        fastRoute.Residency.Should().Be("eu");

        var visionRoute = ziarno.Route(SportRentalZiarnoConfiguration.ProductVisionTask);
        visionRoute.Candidates.Should().ContainSingle();
        visionRoute.Candidates[0].ModelId.Should().Be(OpenAiChatService.PrimaryModel);
        visionRoute.Candidates[0].Temperature.Should().BeNull();

        var realtimeRoute = ziarno.RealtimeRoute(SportRentalZiarnoConfiguration.RealtimeTask("gpt-realtime-2.1"));
        realtimeRoute.Candidates.Should().ContainSingle();
        realtimeRoute.Candidates[0].ModelId.Should().Be("gpt-realtime-2.1");
    }

    [Fact]
    public async Task ChatWithoutConfiguration_ReturnsUnavailableResult()
    {
        var configuration = BuildConfiguration(new Dictionary<string, string?>());
        using var provider = BuildServiceProvider(configuration);
        var ziarno = provider.GetRequiredService<IZiarno>();
        var availability = provider.GetRequiredService<ZiarnoAiAvailability>();
        var service = new OpenAiChatService(
            ziarno,
            availability,
            configuration,
            NullLogger<OpenAiChatService>.Instance);

        var result = await service.ChatAsync(
            "system",
            Array.Empty<ChatTurn>(),
            ChatToolDefinitions.All,
            (_, _) => Task.FromResult("unused"));

        result.Error.Should().Be("openai_not_configured");
        result.Content.Should().Contain("nie jest skonfigurowany");
    }

    [Fact]
    public void ChatToolDefinitions_Exposes18UniqueValidFunctionDeclarations()
    {
        ChatToolDefinitions.Phase1Tools.Should().HaveCount(2);
        ChatToolDefinitions.Phase2Tools.Should().HaveCount(16);
        ChatToolDefinitions.BaseTools.Should().HaveCount(18);
        ChatToolDefinitions.GeneratedTools.Should().HaveCount(3);
        ChatToolDefinitions.All.Should().HaveCount(21);
        ChatToolDefinitions.AllDeclarations.Should().HaveCount(21);

        var names = ChatToolDefinitions.All.Select(t => t.Name).ToList();
        names.Should().OnlyHaveUniqueItems();
        names.Should().Contain(["validate_polish_identifiers", "get_ai_budget_status", "find_customer_by_polish_name"]);

        foreach (var spec in ChatToolDefinitions.All)
        {
            spec.Description.Should().NotBeNullOrWhiteSpace();
            spec.ParametersSchema.ValueKind.Should().Be(JsonValueKind.Object);
            spec.ParametersSchema.GetProperty("type").GetString().Should().Be("object");

            var declaration = spec.ToAiFunctionDeclaration();
            declaration.Name.Should().Be(spec.Name);
            declaration.JsonSchema.ValueKind.Should().Be(JsonValueKind.Object);
        }

        var options = OpenAiChatService.BuildChatOptions(ChatToolDefinitions.All);
        options.Temperature.Should().BeNull();
        options.Tools.Should().HaveCount(21);
    }

    [Fact]
    public void EvaluateResponseTurn_ContentFilterFinishReason_DiscardsToolCalls_D260()
    {
        var call = new FunctionCallContent(
            callId: "call_filtered",
            name: "mark_rental_returned",
            arguments: new Dictionary<string, object?> { ["rental_id"] = Guid.NewGuid().ToString(), ["confirm"] = true });

        var assistantMessage = new AiChatMessage(ChatRole.Assistant, [call]);
        var response = new ChatResponse([assistantMessage])
        {
            FinishReason = ChatFinishReason.ContentFilter
        };

        var decision = OpenAiChatService.EvaluateResponseTurn(response);

        decision.Kind.Should().Be(ChatTurnDecisionKind.StopWithError);
        decision.Error.Should().Be("finish_reason=content_filter");
        decision.ToolCalls.Should().BeEmpty();
    }

    [Fact]
    public void EvaluateResponseTurn_MalformedToolArguments_FlagsMalformedWithoutEmptyJsonFallback_D254()
    {
        var rawBrokenCall = new FunctionCallContent(
            callId: "call_raw",
            name: "update_customer_notes",
            arguments: null)
        {
            AdditionalProperties = new AdditionalPropertiesDictionary
            {
                [ZiarnoKeys.RawToolArguments] = "{\"customer_id_or_email\":\"jan"
            }
        };

        var exceptionCall = new FunctionCallContent(
            callId: "call_ex",
            name: "send_reminder_sms",
            arguments: null)
        {
            Exception = new JsonException("Unexpected end of JSON")
        };

        var validCall = new FunctionCallContent(
            callId: "call_ok",
            name: "get_product_status",
            arguments: new Dictionary<string, object?> { ["sku_or_name"] = "ROW-001" });

        var response = new ChatResponse([new AiChatMessage(ChatRole.Assistant, [rawBrokenCall, exceptionCall, validCall])])
        {
            FinishReason = ChatFinishReason.ToolCalls
        };

        var decision = OpenAiChatService.EvaluateResponseTurn(response);

        decision.Kind.Should().Be(ChatTurnDecisionKind.ExecuteTools);
        decision.ToolCalls.Should().HaveCount(3);
        decision.ToolCalls[0].IsMalformed.Should().BeTrue();
        decision.ToolCalls[0].ArgumentsJson.Should().BeEmpty();
        decision.ToolCalls[1].IsMalformed.Should().BeTrue();
        decision.ToolCalls[1].RefusalReason.Should().Contain("Unexpected end of JSON");
        decision.ToolCalls[2].IsMalformed.Should().BeFalse();
        decision.ToolCalls[2].ArgumentsJson.Should().Contain("ROW-001");
    }

    [Fact]
    public void ProductAiAssistant_CapsImagesToSixAndUsesJsonFormatWithoutTemperature()
    {
        var sevenImages = Enumerable.Range(0, 7)
            .Select(i => (new byte[] { 0xFF, 0xD8, (byte)i }, "image/jpeg"))
            .ToList();

        var messages = ProductAiAssistant.BuildMessages(sevenImages, "Rower elektryczny górski");
        messages.Should().HaveCount(2);
        messages[0].Role.Should().Be(ChatRole.System);
        messages[1].Role.Should().Be(ChatRole.User);
        messages[1].Contents.OfType<TextContent>().Should().ContainSingle()
            .Which.Text.Should().Contain("Rower elektryczny górski");
        messages[1].Contents.OfType<DataContent>().Should().HaveCount(6);

        var options = ProductAiAssistant.BuildChatOptions();
        options.Temperature.Should().BeNull();
        options.ResponseFormat.Should().Be(ChatResponseFormat.Json);

        var parsed = ProductAiAssistant.ParseSuggestion("""
            {
              "name": "Rower MTB Trek Marlin 7",
              "description": "Lekki rower górski.",
              "category": "Rowery",
              "producer": "Trek",
              "model": "Marlin 7",
              "dailyPriceLow": 80,
              "dailyPriceHigh": 120,
              "hourlyPriceLow": 20,
              "hourlyPriceHigh": 30,
              "pricingRationale": "Popularny model aluminiowy."
            }
            """);
        parsed.Name.Should().Be("Rower MTB Trek Marlin 7");
        parsed.Category.Should().Be("Rowery");
        parsed.DailyPriceHigh.Should().Be(120m);
    }

    [Fact]
    public async Task ChatAsync_ExecutesThreeToolRoundsAndFinalToolFreeSynthesis_ViaRealZiarnoResponsesWireProtocol()
    {
        var round0Reply = FaultyReply.Body(BuildResponsesFunctionCallJson("resp_0", "call_r0", "count_active_rentals", "{}"));
        var round1Reply = FaultyReply.Body(BuildResponsesFunctionCallJson("resp_1", "call_r1", "get_product_status", "{\"sku_or_name\":\"ROW-1\"}"));
        var round2Reply = FaultyReply.Body(BuildResponsesFunctionCallJson("resp_2", "call_r2", "get_overdue_rentals", "{}"));
        var synthesisReply = FaultyReply.Body(BuildResponsesTextJson("resp_3", "Masz 2 aktywne wypożyczenia, Rower ROW-1 jest dostępny i nie ma opóźnień."));

        await using var provider = FaultyProvider.Create(
            FaultyScriptExhaustion.FailOnExhaustion,
            round0Reply,
            round1Reply,
            round2Reply,
            synthesisReply);

        var configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            ["OpenAI:Endpoint"] = $"{provider.Url.TrimEnd('/')}/v1",
            ["OpenAI:ProviderType"] = "OpenAI",
            ["OpenAI:ApiKey"] = "test-wire-key",
            ["OpenAI:TextDeployment"] = OpenAiChatService.PrimaryModel
        });

        await using var app = BuildAppWithLedger(configuration);
        var sp = app.Services;
        var service = new OpenAiChatService(
            sp.GetRequiredService<IZiarno>(),
            sp.GetRequiredService<ZiarnoAiAvailability>(),
            configuration,
            NullLogger<OpenAiChatService>.Instance);

        var result = await service.ChatAsync(
            systemPrompt: "Jesteś asystentem wypożyczalni.",
            history: [new ChatTurn("Sprawdź stan wypożyczalni.", IsUser: true)],
            tools: ChatToolDefinitions.All,
            toolHandler: (name, args) => Task.FromResult(JsonSerializer.Serialize(new { tool = name, ok = true, args })));

        result.Error.Should().BeNull();
        result.Content.Should().Contain("Masz 2 aktywne wypożyczenia");
        result.ToolCallsExecuted.Should().HaveCount(3);
        result.ToolCallsExecuted.Select(t => t.FunctionName).Should().Equal(
            "count_active_rentals",
            "get_product_status",
            "get_overdue_rentals");

        provider.VerifyScriptComplete();
        provider.Bodies.Should().HaveCount(4);

        foreach (var body in provider.Bodies)
        {
            body.Should().NotContain("\"temperature\"");
        }

        provider.Bodies[1].Should().Contain("call_r0");
        provider.Bodies[2].Should().Contain("call_r1");
        provider.Bodies[3].Should().Contain("call_r2");

        // Final synthesis request (index 3) must disable further tool calls so executed tool results are never lost.
        using (var synthesisDoc = JsonDocument.Parse(provider.Bodies[3]))
        {
            var hasTools = synthesisDoc.RootElement.TryGetProperty("tools", out var toolsEl) &&
                           toolsEl.ValueKind == JsonValueKind.Array &&
                           toolsEl.GetArrayLength() > 0;
            hasTools.Should().BeFalse();
        }

        var ledger = sp.GetRequiredService<KombajnAiLedger>();
        var summary = ledger.GetSummary(null);
        summary.ExternalCalls.Should().Be(4);
        summary.PolicyViolationCalls.Should().Be(0);
    }

    [Fact]
    public async Task ChatAsync_ProviderServerError_MasksRawUpstreamExceptionDetails()
    {
        await using var provider = new FaultyProvider(
            FaultyReply.ServerError(500, "{\"error\":{\"message\":\"SENSITIVE_UPSTREAM_SECRET_TRACE_991\"}}"));

        var configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            ["OpenAI:Endpoint"] = $"{provider.Url.TrimEnd('/')}/v1",
            ["OpenAI:ProviderType"] = "OpenAI",
            ["OpenAI:ApiKey"] = "test-wire-key",
            ["OpenAI:TextDeployment"] = OpenAiChatService.PrimaryModel
        });

        await using var app = BuildAppWithLedger(configuration);
        var sp = app.Services;
        var service = new OpenAiChatService(
            sp.GetRequiredService<IZiarno>(),
            sp.GetRequiredService<ZiarnoAiAvailability>(),
            configuration,
            NullLogger<OpenAiChatService>.Instance);

        var result = await service.ChatAsync(
            systemPrompt: "system",
            history: [new ChatTurn("Cześć", IsUser: true)],
            tools: ChatToolDefinitions.All,
            toolHandler: (_, _) => Task.FromResult("{}"));

        result.Error.Should().Be("chat_provider_error");
        result.Error.Should().NotContain("SENSITIVE_UPSTREAM_SECRET_TRACE_991");
        result.Content.Should().NotContain("SENSITIVE_UPSTREAM_SECRET_TRACE_991");
    }

    private static string BuildResponsesFunctionCallJson(string responseId, string callId, string name, string argumentsJson) =>
        JsonSerializer.Serialize(new
        {
            id = responseId,
            @object = "response",
            status = "completed",
            model = OpenAiChatService.PrimaryModel,
            output = new object[]
            {
                new
                {
                    type = "function_call",
                    id = $"fc_{callId}",
                    call_id = callId,
                    name,
                    arguments = argumentsJson
                }
            },
            usage = new
            {
                input_tokens = 120,
                output_tokens = 25,
                total_tokens = 145
            }
        });

    private static string BuildResponsesTextJson(string responseId, string text) =>
        JsonSerializer.Serialize(new
        {
            id = responseId,
            @object = "response",
            status = "completed",
            model = OpenAiChatService.PrimaryModel,
            output = new object[]
            {
                new
                {
                    type = "message",
                    id = $"msg_{responseId}",
                    status = "completed",
                    role = "assistant",
                    content = new object[]
                    {
                        new
                        {
                            type = "output_text",
                            text
                        }
                    }
                }
            },
            usage = new
            {
                input_tokens = 200,
                output_tokens = 40,
                total_tokens = 240
            }
        });

    private static WebApplication BuildAppWithLedger(IConfiguration configuration)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Configuration.AddConfiguration(configuration);
        builder.Logging.ClearProviders();
        builder.AddKombajn(o => o.ServiceName = "sportrental-unit");
        builder.AddKombajnAi();
        builder.Services.AddSingleton<ILlmUsageSink, KombajnAiUsageBridge>();
        builder.Services.AddSportRentalZiarno(builder.Configuration);
        return builder.Build();
    }

    private static ZiarnoAiAvailability CreateAvailability(Dictionary<string, string?> values) =>
        new(BuildConfiguration(values), NullLogger<ZiarnoAiAvailability>.Instance);

    private static ServiceProvider BuildServiceProvider(IConfiguration configuration)
    {
        var services = new ServiceCollection();
        services.AddLogging(b => b.ClearProviders());
        services.AddSportRentalZiarno(configuration);
        return services.BuildServiceProvider();
    }

    private static IConfiguration BuildConfiguration(Dictionary<string, string?> values) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(values)
            .Build();
}
