using System.Text.Json;
using OpenAI.Chat;
using SportRental.Admin.Services.Ai;

namespace SportRental.Admin.Services.Chat;

/// <summary>
/// Wrapper na Azure OpenAI ChatClient — realizuje multi-turn z function calling.
/// Używa wyłącznie aktualnych modeli rodziny GPT-6 (gpt-6.1-sol-eu / gpt-6-luna-eu)
/// bez niestandardowego parametru temperature.
/// </summary>
public sealed class OpenAiChatService
{
    public const string PrimaryModel = "gpt-6.1-sol-eu";
    public const string FastModel = "gpt-6-luna-eu";

    private readonly AzureOpenAiClientProvider _clientProvider;
    private readonly string _defaultDeployment;
    private readonly ILogger<OpenAiChatService> _logger;

    /// <summary>Whitelist aktualnych modeli/deploymentów dostępnych w UI.</summary>
    public static readonly HashSet<string> AllowedDeployments = new(StringComparer.OrdinalIgnoreCase)
    {
        PrimaryModel,
        FastModel
    };

    public OpenAiChatService(
        AzureOpenAiClientProvider clientProvider,
        IConfiguration config,
        ILogger<OpenAiChatService> logger)
    {
        _clientProvider = clientProvider;
        _defaultDeployment = NormalizeModelName(config["OpenAI:TextDeployment"]);
        _logger = logger;
    }

    public string DefaultDeployment => _defaultDeployment;

    public bool IsAvailable => _clientProvider.IsConfigured;

    public static string NormalizeModelName(string? configured)
    {
        if (string.IsNullOrWhiteSpace(configured))
            return PrimaryModel;

        if (AllowedDeployments.Contains(configured))
            return configured;

        if (configured.Contains("mini", StringComparison.OrdinalIgnoreCase) ||
            configured.Contains("luna", StringComparison.OrdinalIgnoreCase))
        {
            return FastModel;
        }

        return PrimaryModel;
    }

    public async Task<ChatCompletionResult> ChatAsync(
        string systemPrompt,
        IReadOnlyList<ChatTurn> history,
        IReadOnlyList<ChatTool> tools,
        Func<string, string, Task<string>> toolHandler,
        string? overrideDeployment = null,
        CancellationToken ct = default)
    {
        var client = _clientProvider.Client;
        if (client is null)
        {
            return new ChatCompletionResult
            {
                Content = "Asystent AI nie jest skonfigurowany dla tego środowiska.",
                Error = "openai_not_configured"
            };
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(60));
        ct = timeoutCts.Token;

        var deployment = !string.IsNullOrWhiteSpace(overrideDeployment) && AllowedDeployments.Contains(overrideDeployment)
            ? overrideDeployment
            : _defaultDeployment;
        var chat = client.GetChatClient(deployment);

        var messages = new List<OpenAI.Chat.ChatMessage>
        {
            new SystemChatMessage(systemPrompt)
        };
        foreach (var turn in history)
        {
            messages.Add(turn.IsUser ? new UserChatMessage(turn.Content) : new AssistantChatMessage(turn.Content));
        }

        // Nie ustawiamy niestandardowego Temperature (wymóg modeli z rodziny GPT-6.1).
        var options = new ChatCompletionOptions();
        foreach (var t in tools) options.Tools.Add(t);

        var toolCallsExecuted = new List<ExecutedToolCall>();

        for (int round = 0; round < 3; round++)
        {
            ChatCompletion completion;
            try
            {
                var resp = await chat.CompleteChatAsync(messages, options, ct);
                completion = resp.Value;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Azure OpenAI ChatCompletion failed (round {Round})", round);
                return new ChatCompletionResult
                {
                    Content = "Przepraszam, asystent jest chwilowo niedostępny. Spróbuj za moment.",
                    ToolCallsExecuted = toolCallsExecuted,
                    Error = ex.Message
                };
            }

            if (completion.FinishReason == ChatFinishReason.Stop)
            {
                var text = string.Concat(completion.Content.Select(c => c.Text));
                return new ChatCompletionResult { Content = text, ToolCallsExecuted = toolCallsExecuted };
            }

            if (completion.FinishReason == ChatFinishReason.ToolCalls)
            {
                messages.Add(new AssistantChatMessage(completion));

                foreach (var tc in completion.ToolCalls)
                {
                    var argsJson = tc.FunctionArguments?.ToString() ?? "{}";
                    string toolResult;
                    try
                    {
                        toolResult = await toolHandler(tc.FunctionName, argsJson);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Tool call {Name} failed", tc.FunctionName);
                        toolResult = JsonSerializer.Serialize(new { error = ex.Message });
                    }

                    toolCallsExecuted.Add(new ExecutedToolCall(tc.FunctionName, argsJson, toolResult));
                    messages.Add(new ToolChatMessage(tc.Id, toolResult));
                }
                continue;
            }

            var partial = completion.Content.Count > 0 ? completion.Content[0].Text : string.Empty;
            return new ChatCompletionResult
            {
                Content = string.IsNullOrWhiteSpace(partial)
                    ? "Odpowiedź została obcięta lub odfiltrowana."
                    : partial,
                ToolCallsExecuted = toolCallsExecuted,
                Error = $"finish_reason={completion.FinishReason}"
            };
        }

        return new ChatCompletionResult
        {
            Content = "Asystent nie mógł zakończyć rozważań w 3 rundach — spróbuj zadać pytanie inaczej.",
            ToolCallsExecuted = toolCallsExecuted,
            Error = "max_rounds_exceeded"
        };
    }
}

public sealed record ChatTurn(string Content, bool IsUser);

public sealed record ExecutedToolCall(string FunctionName, string ArgumentsJson, string ResultJson);

public sealed class ChatCompletionResult
{
    public string Content { get; set; } = string.Empty;
    public IReadOnlyList<ExecutedToolCall> ToolCallsExecuted { get; set; } = Array.Empty<ExecutedToolCall>();
    public string? Error { get; set; }
}
