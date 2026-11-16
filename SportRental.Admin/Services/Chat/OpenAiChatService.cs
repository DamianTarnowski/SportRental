using System.Text.Json;
using Microsoft.Extensions.AI;
using SportRental.Admin.Services.Ai;
using Ziarno;
using Ziarno.Budgets;
using AiChatMessage = Microsoft.Extensions.AI.ChatMessage;

namespace SportRental.Admin.Services.Chat;

/// <summary>
/// Usługa czatu wieloturowego oparta na <c>Ziarno</c> (<see cref="IZiarno"/> + <c>Microsoft.Extensions.AI</c>).
/// Używa wyłącznie aktualnych modeli rodziny GPT-6 (<c>gpt-6.1-sol-eu</c> / <c>gpt-6-luna-eu</c>)
/// bez niestandardowego parametru <c>Temperature</c> oraz egzekwuje zabezpieczenia D254 i D260 dla wywołań narzędzi.
/// </summary>
public sealed class OpenAiChatService
{
    public const string PrimaryModel = "gpt-6.1-sol-eu";
    public const string FastModel = "gpt-6-luna-eu";

    private readonly IZiarno _ziarno;
    private readonly ZiarnoAiAvailability _availability;
    private readonly string _defaultDeployment;
    private readonly ILogger<OpenAiChatService> _logger;

    /// <summary>Whitelist aktualnych modeli/deploymentów dostępnych w UI.</summary>
    public static readonly HashSet<string> AllowedDeployments = new(StringComparer.OrdinalIgnoreCase)
    {
        PrimaryModel,
        FastModel
    };

    public OpenAiChatService(
        IZiarno ziarno,
        ZiarnoAiAvailability availability,
        IConfiguration config,
        ILogger<OpenAiChatService> logger)
    {
        _ziarno = ziarno;
        _availability = availability;
        _defaultDeployment = NormalizeModelName(config["OpenAI:TextDeployment"]);
        _logger = logger;
    }

    public string DefaultDeployment => _defaultDeployment;

    public bool IsAvailable => _availability.IsConfigured;

    public static string NormalizeModelName(string? configured)
    {
        if (string.IsNullOrWhiteSpace(configured))
            return PrimaryModel;

        var trimmed = configured.Trim();
        if (AllowedDeployments.Contains(trimmed))
            return string.Equals(trimmed, FastModel, StringComparison.OrdinalIgnoreCase) ? FastModel : PrimaryModel;

        if (trimmed.Contains("mini", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Contains("luna", StringComparison.OrdinalIgnoreCase))
        {
            return FastModel;
        }

        return PrimaryModel;
    }

    public static List<AiChatMessage> BuildInitialMessages(string systemPrompt, IReadOnlyList<ChatTurn> history)
    {
        var messages = new List<AiChatMessage>(history.Count + 1)
        {
            new(ChatRole.System, systemPrompt)
        };
        foreach (var turn in history)
        {
            messages.Add(new AiChatMessage(turn.IsUser ? ChatRole.User : ChatRole.Assistant, turn.Content));
        }
        return messages;
    }

    public static ChatOptions BuildChatOptions(IReadOnlyList<ChatToolSpec> tools)
    {
        // Nie ustawiamy niestandardowego Temperature (wymóg modeli z rodziny GPT-6.1 oraz reguł Kombajn.AI).
        return new ChatOptions
        {
            Temperature = null,
            Tools = tools.Count > 0
                ? tools.Select(static t => (AITool)t.ToAiFunctionDeclaration()).ToList()
                : null
        };
    }

    /// <summary>
    /// Klasyfikuje odpowiedź modelu zgodnie z inwariantami bezpieczeństwa Ziarna:
    /// - D260: odpowiedź zatrzymana przez <see cref="ChatFinishReason.ContentFilter"/> nigdy nie wykonuje narzędzi.
    /// - D254: wywołanie narzędzia z błędem parsowania (<see cref="FunctionCallContent.Exception"/> lub <see cref="ZiarnoKeys.RawToolArguments"/>)
    ///   jest odrzucane przed wywołaniem handlera domenowego zamiast podstawiania pustego <c>{}</c>.
    /// </summary>
    public static ChatTurnDecision EvaluateResponseTurn(ChatResponse response)
    {
        if (response.FinishReason == ChatFinishReason.ContentFilter)
        {
            var filteredText = response.Text;
            return new ChatTurnDecision(
                Kind: ChatTurnDecisionKind.StopWithError,
                Text: string.IsNullOrWhiteSpace(filteredText)
                    ? "Odpowiedź została obcięta lub odfiltrowana."
                    : filteredText,
                Error: "finish_reason=content_filter",
                ToolCalls: Array.Empty<ValidatedToolCall>());
        }

        var functionCalls = response.Messages
            .SelectMany(static m => m.Contents.OfType<FunctionCallContent>())
            .ToList();

        if (functionCalls.Count > 0)
        {
            var validated = new List<ValidatedToolCall>(functionCalls.Count);
            foreach (var call in functionCalls)
            {
                var hasRawUnparsed = call.AdditionalProperties is not null &&
                    call.AdditionalProperties.ContainsKey(ZiarnoKeys.RawToolArguments);
                if (call.Exception is not null || hasRawUnparsed)
                {
                    var reason = call.Exception?.Message ?? "Nieprawidłowy JSON argumentów narzędzia.";
                    validated.Add(new ValidatedToolCall(
                        CallId: call.CallId,
                        FunctionName: call.Name,
                        ArgumentsJson: string.Empty,
                        IsMalformed: true,
                        RefusalReason: reason));
                    continue;
                }

                var argsJson = call.Arguments is { Count: > 0 }
                    ? JsonSerializer.Serialize(call.Arguments)
                    : "{}";
                validated.Add(new ValidatedToolCall(
                    CallId: call.CallId,
                    FunctionName: call.Name,
                    ArgumentsJson: argsJson,
                    IsMalformed: false,
                    RefusalReason: null));
            }

            return new ChatTurnDecision(
                Kind: ChatTurnDecisionKind.ExecuteTools,
                Text: string.Empty,
                Error: null,
                ToolCalls: validated);
        }

        if (response.FinishReason is null || response.FinishReason == ChatFinishReason.Stop || response.FinishReason == ChatFinishReason.ToolCalls)
        {
            return new ChatTurnDecision(
                Kind: ChatTurnDecisionKind.FinalAnswer,
                Text: response.Text ?? string.Empty,
                Error: null,
                ToolCalls: Array.Empty<ValidatedToolCall>());
        }

        var partial = response.Text;
        return new ChatTurnDecision(
            Kind: ChatTurnDecisionKind.StopWithError,
            Text: string.IsNullOrWhiteSpace(partial)
                ? "Odpowiedź została obcięta lub odfiltrowana."
                : partial,
            Error: $"finish_reason={response.FinishReason.Value.Value}",
            ToolCalls: Array.Empty<ValidatedToolCall>());
    }

    public async Task<ChatCompletionResult> ChatAsync(
        string systemPrompt,
        IReadOnlyList<ChatTurn> history,
        IReadOnlyList<ChatToolSpec> tools,
        Func<string, string, Task<string>> toolHandler,
        string? overrideDeployment = null,
        CancellationToken ct = default,
        BudgetSubject? budgetSubject = null,
        string? operationName = null)
    {
        if (!_availability.IsConfigured)
        {
            return new ChatCompletionResult
            {
                Content = "Asystent AI nie jest skonfigurowany dla tego środowiska.",
                Error = "openai_not_configured"
            };
        }

        var deployment = !string.IsNullOrWhiteSpace(overrideDeployment) && AllowedDeployments.Contains(overrideDeployment.Trim())
            ? NormalizeModelName(overrideDeployment)
            : _defaultDeployment;
        var taskName = SportRentalZiarnoConfiguration.ResolveChatTask(deployment);

        var route = _ziarno.Route(taskName);
        if (route.Candidates.Count != 1 ||
            !string.Equals(route.Candidates[0].ModelId, deployment, StringComparison.OrdinalIgnoreCase))
        {
            return new ChatCompletionResult
            {
                Content = "Konfiguracja trasy modelu AI jest niespójna.",
                Error = "invalid_model_route"
            };
        }

        var chat = _ziarno.Chat(taskName);

        using var budgetScope = budgetSubject is not null ? LlmBudget.For(budgetSubject) : null;
        using var operationScope = AiOperationScope.Begin(operationName ?? "sportrental-chat-turn", version: "ziarno-50-v1");

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(60));
        ct = timeoutCts.Token;

        var messages = BuildInitialMessages(systemPrompt, history);
        var options = BuildChatOptions(tools);
        var toolCallsExecuted = new List<ExecutedToolCall>();

        for (var round = 0; round < 3; round++)
        {
            ChatResponse response;
            try
            {
                response = await chat.GetResponseAsync(messages, options, ct);
            }
            catch (LlmException ex) when (ex.Kind == LlmErrorKind.BudgetExceeded)
            {
                _logger.LogWarning("Ziarno AI budget exceeded for task {Task} (round {Round}, counter={Counter})",
                    taskName, round, ex.Budget?.Counter);
                return new ChatCompletionResult
                {
                    Content = ZiarnoBudgetMessages.FormatPolishMessage(ex),
                    ToolCallsExecuted = toolCallsExecuted,
                    Error = "ai_budget_exceeded",
                    IsBudgetExceeded = true
                };
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Ziarno chat failed for task {Task} (round {Round})", taskName, round);
                return new ChatCompletionResult
                {
                    Content = "Przepraszam, asystent jest chwilowo niedostępny. Spróbuj za moment.",
                    ToolCallsExecuted = toolCallsExecuted,
                    Error = "chat_provider_error"
                };
            }

            var decision = EvaluateResponseTurn(response);
            if (decision.Kind == ChatTurnDecisionKind.FinalAnswer)
            {
                return new ChatCompletionResult
                {
                    Content = decision.Text,
                    ToolCallsExecuted = toolCallsExecuted
                };
            }

            if (decision.Kind == ChatTurnDecisionKind.StopWithError)
            {
                return new ChatCompletionResult
                {
                    Content = decision.Text,
                    ToolCallsExecuted = toolCallsExecuted,
                    Error = decision.Error
                };
            }

            foreach (var assistantMsg in response.Messages)
            {
                messages.Add(assistantMsg);
            }

            var resultContents = new List<AIContent>(decision.ToolCalls.Count);
            foreach (var tc in decision.ToolCalls)
            {
                if (tc.IsMalformed)
                {
                    var malformedPayload = JsonSerializer.Serialize(new
                    {
                        error = "malformed_tool_arguments",
                        detail = tc.RefusalReason
                    });
                    resultContents.Add(new FunctionResultContent(tc.CallId, malformedPayload));
                    continue;
                }

                string toolResult;
                try
                {
                    toolResult = await toolHandler(tc.FunctionName, tc.ArgumentsJson);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Tool call {Name} failed", tc.FunctionName);
                    toolResult = JsonSerializer.Serialize(new { error = "tool_execution_failed" });
                }

                toolCallsExecuted.Add(new ExecutedToolCall(tc.FunctionName, tc.ArgumentsJson, toolResult));
                resultContents.Add(new FunctionResultContent(tc.CallId, toolResult));
            }

            messages.Add(new AiChatMessage(ChatRole.Tool, resultContents));
        }

        // Po 3 rundach narzędzi wykonujemy jedną finalną syntezę odpowiedzi z ToolMode.None,
        // aby nigdy nie porzucić wykonanych już operacji zapisu/odczytu z ostatniej rundy.
        try
        {
            var synthesisOptions = new ChatOptions
            {
                Temperature = null,
                ToolMode = ChatToolMode.None,
                Tools = null
            };
            var synthesisResponse = await chat.GetResponseAsync(messages, synthesisOptions, ct);
            var synthesisDecision = EvaluateResponseTurn(synthesisResponse);
            if (synthesisDecision.Kind == ChatTurnDecisionKind.FinalAnswer &&
                !string.IsNullOrWhiteSpace(synthesisDecision.Text))
            {
                return new ChatCompletionResult
                {
                    Content = synthesisDecision.Text,
                    ToolCallsExecuted = toolCallsExecuted
                };
            }

            if (synthesisDecision.Kind == ChatTurnDecisionKind.StopWithError)
            {
                return new ChatCompletionResult
                {
                    Content = synthesisDecision.Text,
                    ToolCallsExecuted = toolCallsExecuted,
                    Error = synthesisDecision.Error
                };
            }
        }
        catch (LlmException ex) when (ex.Kind == LlmErrorKind.BudgetExceeded)
        {
            _logger.LogWarning("Ziarno AI budget exceeded on final synthesis for task {Task}", taskName);
            return new ChatCompletionResult
            {
                Content = ZiarnoBudgetMessages.FormatPolishMessage(ex),
                ToolCallsExecuted = toolCallsExecuted,
                Error = "ai_budget_exceeded",
                IsBudgetExceeded = true
            };
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Ziarno final synthesis failed for task {Task}", taskName);
            return new ChatCompletionResult
            {
                Content = "Przepraszam, asystent jest chwilowo niedostępny. Spróbuj za moment.",
                ToolCallsExecuted = toolCallsExecuted,
                Error = "chat_provider_error"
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

public enum ChatTurnDecisionKind
{
    FinalAnswer,
    ExecuteTools,
    StopWithError
}

public sealed record ValidatedToolCall(
    string CallId,
    string FunctionName,
    string ArgumentsJson,
    bool IsMalformed,
    string? RefusalReason);

public sealed record ChatTurnDecision(
    ChatTurnDecisionKind Kind,
    string Text,
    string? Error,
    IReadOnlyList<ValidatedToolCall> ToolCalls);

public sealed record ChatTurn(string Content, bool IsUser);

public sealed record ExecutedToolCall(string FunctionName, string ArgumentsJson, string ResultJson);

public sealed class ChatCompletionResult
{
    public string Content { get; set; } = string.Empty;
    public IReadOnlyList<ExecutedToolCall> ToolCallsExecuted { get; set; } = Array.Empty<ExecutedToolCall>();
    public string? Error { get; set; }
    public bool IsBudgetExceeded { get; set; }
}
