using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Caching.Memory;
using SportRental.Admin.Services.Ai;
using SportRental.Infrastructure.Domain;
using Ziarno.Tools;

namespace SportRental.Admin.Services.Chat;

/// <summary>
/// Dispatcher dla function tool calls od asystenta. Obsługuje narzędzia domenowe oraz
/// narzędzia wygenerowane w czasie kompilacji przez <c>Ziarno.Generators</c> (<see cref="SportRentalGeneratedTools"/>),
/// a w ścieżce czatu wykonuje je przez <see cref="SportRentalZiarnoToolbox"/> z audytem <see cref="SportRentalToolAuditSink"/>
/// i znacznikami danych niezaufanych <c>&lt;tool_data&gt;</c>.
/// </summary>
public sealed class ChatToolHandler
{
    private readonly FeedbackService _feedback;
    private readonly ReadToolService _read;
    private readonly WriteToolService _write;
    private readonly GoodsTools _goods;
    private readonly VisibilityTools _visibility;
    private readonly AiProposals _proposals;
    private readonly SportRentalZiarnoToolbox? _toolbox;
    private readonly IInjectionGuard? _defaultGuard;
    private readonly ILogger<ChatToolHandler> _logger;

    public ChatToolHandler(
        FeedbackService feedback,
        ReadToolService read,
        WriteToolService write,
        GoodsTools goods,
        VisibilityTools visibility,
        IMemoryCache cache,
        ILogger<ChatToolHandler> logger,
        SportRentalZiarnoToolbox? toolbox = null,
        IInjectionGuard? defaultGuard = null)
    {
        _feedback = feedback;
        _read = read;
        _write = write;
        _goods = goods;
        _visibility = visibility;
        _proposals = new AiProposals(cache);
        _toolbox = toolbox;
        _defaultGuard = defaultGuard;
        _logger = logger;
    }

    /// <summary>
    /// Tworzy delegat wykonawczy na jedną pełną turę rozmowy użytkownika: jedna lista <see cref="Toolbox.For"/>
    /// współdzieli stan <see cref="InjectionResponse.WarnAndHoldWrites"/> we wszystkich rundach narzędzi tej tury.
    /// </summary>
    public Func<string, string, Task<string>> CreateTurnDispatcher(
        ChatToolContext context,
        IInjectionGuard? guard = null,
        CancellationToken ct = default)
    {
        if (_toolbox is null)
        {
            return (name, rawArgs) => HandleAsync(name, rawArgs, context, ct);
        }

        var effectiveGuard = guard ?? _defaultGuard;
        var bound = _toolbox.BuildBoundFunctions(
            context,
            (name, rawArgs) => HandleAsync(name, rawArgs, context, ct),
            ToolWriteMode.AutoExecute,
            effectiveGuard);

        return async (name, rawArgs) =>
        {
            try
            {
                return await _toolbox.InvokeBoundToolAsync(bound, name, rawArgs, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Toolbox execution of {Name} failed", name);
                return JsonSerializer.Serialize(new { error = "tool_execution_failed", details = "Wystąpił błąd podczas wykonywania narzędzia." });
            }
        };
    }

    /// <summary>
    /// Wykonuje narzędzie przez pełny potok <see cref="Toolbox"/> Ziarna (kontekst serwera <see cref="ToolContext"/>,
    /// opakowanie danych niezaufanych <c>&lt;tool_data&gt;</c>, ochrona przed prompt injection i zapis w <c>AuditLogs</c>).
    /// </summary>
    public Task<string> ExecuteWithToolboxAsync(
        string functionName,
        string argsJson,
        ChatToolContext context,
        IInjectionGuard? guard = null,
        CancellationToken ct = default) =>
        CreateTurnDispatcher(context, guard, ct)(functionName, argsJson);

    public IReadOnlyList<AiProposal> PendingProposals(ChatToolContext context) => _proposals.Waiting(context.TenantId, Actor(context));

    public void DiscardProposals(ChatToolContext context) => _proposals.Discard(context.TenantId, Actor(context));

    /// <summary>
    /// Wykonuje propozycje, które człowiek widział i zatwierdził kliknięciem. Model nie bierze w tym udziału,
    /// a propozycja z innej karty albo z rozmowy głosowej nie przejdzie przy okazji.
    /// </summary>
    public async Task<string> ConfirmProposalsAsync(ChatToolContext context, IReadOnlyList<AiProposal> shown, CancellationToken ct = default)
    {
        List<string> results = [];
        foreach (var proposal in shown)
        {
            var result = PendingProposals(context).Contains(proposal)
                ? await ConfirmAsync(context, proposal, ct) : "Ta propozycja wygasła. Napisz jeszcze raz, co zmienić.";
            if (!results.Contains(result))
                results.Add(result);
        }
        return string.Join('\n', results);
    }

    private async Task<string> ConfirmAsync(ChatToolContext context, AiProposal proposal, CancellationToken ct)
    {
        using var answer = JsonDocument.Parse(await HandleAsync(proposal.Tool, proposal.ConfirmedArguments(), context, ct));
        var root = answer.RootElement;
        if (root.TryGetProperty("saved", out _))
            return "Zapisane.";
        if (root.TryGetProperty("sent", out _))
            return "Wiadomość wysłana.";
        if (root.TryGetProperty("awaiting_confirmation", out _))
            return "Dane zmieniły się w międzyczasie. Sprawdź nową propozycję.";
        return root.TryGetProperty("details", out var details) && details.GetString() is { Length: > 0 } reason
            ? reason
            : "Nie udało się zapisać. Spróbuj ponownie.";
    }

    private static AiActor Actor(ChatToolContext context) => new(ResolveActorGuid(context), context.UserEmail);

    /// <summary>
    /// Przetwarza pojedynczy tool call w kontekście aktualnego użytkownika.
    /// </summary>
    public async Task<string> HandleAsync(
        string functionName,
        string argsJson,
        ChatToolContext context,
        CancellationToken ct = default)
    {
        try
        {
            return functionName switch
            {
                // Faza 1 — write tools
                "report_bug" => await HandleReportBug(argsJson, context, ct),
                "submit_feedback" => await HandleSubmitFeedback(argsJson, context, ct),
                // Faza 2 — read tools
                "get_today_rentals" => await _read.GetTodayRentalsAsync(context.TenantId, ct),
                "get_product_status" => await HandleGetProduct(argsJson, context, ct),
                "get_customer_trust" => await HandleGetCustomer(argsJson, context, ct),
                "count_active_rentals" => await _read.CountActiveRentalsAsync(context.TenantId, ct),
                // Faza 4 — extended read tools
                "search_rentals" => await HandleSearchRentals(argsJson, context, ct),
                "get_overdue_rentals" => await _read.GetOverdueRentalsAsync(context.TenantId, ct),
                "get_pending_actions" => await _read.GetPendingActionsAsync(context.TenantId, ct),
                "get_revenue_summary" => await HandleRevenueSummary(argsJson, context, ct),
                "get_customer_history" => await HandleCustomerHistory(argsJson, context, ct),
                "find_rental_by_sku" => await HandleFindRentalBySku(argsJson, context, ct),
                // Faza 5b — additional read tools
                "get_top_customers" => await HandleTopCustomers(argsJson, context, ct),
                "get_top_products" => await HandleTopProducts(argsJson, context, ct),
                // Towary na sprzedaż
                "get_goods_status" => await _goods.ReadStatusAsync(context.TenantId, Read<GoodsQueryArgs>(argsJson).Query, ct),
                "get_goods_orders" => await _goods.ReadOrdersAsync(context.TenantId, Read<GoodsOrdersArgs>(argsJson).OnlyOpen ?? true, ct),
                "get_visibility" => await _visibility.ReadAsync(context.TenantId, ct),
                "add_goods" => await _goods.AddAsync(context.TenantId, Read<NewGoods>(argsJson), Actor(context), context.RequestId, ct),
                "change_goods" => await _goods.ChangeAsync(context.TenantId, Read<GoodsEdit>(argsJson), Actor(context), context.RequestId, ct),
                "get_employee_list" => await _read.GetEmployeeListAsync(context.TenantId, ct),
                "forecast_demand" => await HandleForecast(argsJson, context, ct),
                // Faza 5c — write tools z confirmation
                "update_customer_notes" => await HandleUpdateNotes(argsJson, context, ct),
                "mark_rental_returned" => await HandleMarkReturned(argsJson, context, ct),
                "send_reminder_sms" => await HandleSendSms(argsJson, context, ct),
                // Narzędzia Ziarno.Generators ([ZiarnoTool]) wywoływane np. z kanału Realtime /function/{name}
                "validate_polish_identifiers" or "get_ai_budget_status" or "find_customer_by_polish_name" when _toolbox is not null =>
                    await ExecuteWithToolboxAsync(functionName, argsJson, context, guard: _defaultGuard, ct),
                _ => JsonSerializer.Serialize(new { error = $"Unknown tool: {functionName}" })
            };
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Tool {Name} failed", functionName);
            return JsonSerializer.Serialize(new { error = "tool_execution_failed", details = "Wystąpił błąd podczas wykonywania narzędzia." });
        }
    }

    private async Task<string> HandleGetProduct(string argsJson, ChatToolContext ctx, CancellationToken ct)
    {
        var args = JsonSerializer.Deserialize<GetProductArgs>(argsJson) ?? new GetProductArgs();
        return await _read.GetProductStatusAsync(ctx.TenantId, args.SkuOrName ?? string.Empty, ct, args.Pickup, args.ReturnAt);
    }

    private async Task<string> HandleGetCustomer(string argsJson, ChatToolContext ctx, CancellationToken ct)
    {
        var args = JsonSerializer.Deserialize<GetCustomerArgs>(argsJson) ?? new GetCustomerArgs();
        return await _read.GetCustomerTrustAsync(ctx.TenantId, args.Query ?? string.Empty, ct);
    }

    private async Task<string> HandleSearchRentals(string argsJson, ChatToolContext ctx, CancellationToken ct)
    {
        var args = JsonSerializer.Deserialize<SearchRentalsArgs>(argsJson) ?? new SearchRentalsArgs();
        return await _read.SearchRentalsAsync(ctx.TenantId, args.CustomerQuery, args.Status, args.DaysAhead, args.DaysBehind, ct);
    }

    private async Task<string> HandleRevenueSummary(string argsJson, ChatToolContext ctx, CancellationToken ct)
    {
        var args = JsonSerializer.Deserialize<PeriodArgs>(argsJson) ?? new PeriodArgs();
        return await _read.GetRevenueSummaryAsync(ctx.TenantId, args.Period, ct);
    }

    private async Task<string> HandleCustomerHistory(string argsJson, ChatToolContext ctx, CancellationToken ct)
    {
        var args = JsonSerializer.Deserialize<GetCustomerArgs>(argsJson) ?? new GetCustomerArgs();
        return await _read.GetCustomerHistoryAsync(ctx.TenantId, args.Query ?? string.Empty, ct);
    }

    private async Task<string> HandleFindRentalBySku(string argsJson, ChatToolContext ctx, CancellationToken ct)
    {
        var args = JsonSerializer.Deserialize<SkuArgs>(argsJson) ?? new SkuArgs();
        return await _read.FindRentalBySkuAsync(ctx.TenantId, args.Sku ?? string.Empty, ct);
    }

    private sealed class GetProductArgs
    {
        [System.Text.Json.Serialization.JsonPropertyName("sku_or_name")] public string? SkuOrName { get; set; }
        [System.Text.Json.Serialization.JsonPropertyName("pickup")] public string? Pickup { get; set; }
        [System.Text.Json.Serialization.JsonPropertyName("return_at")] public string? ReturnAt { get; set; }
    }

    private sealed class GetCustomerArgs
    {
        [System.Text.Json.Serialization.JsonPropertyName("query")] public string? Query { get; set; }
    }

    private sealed class SearchRentalsArgs
    {
        [System.Text.Json.Serialization.JsonPropertyName("customer_query")] public string? CustomerQuery { get; set; }
        [System.Text.Json.Serialization.JsonPropertyName("status")] public string? Status { get; set; }
        [System.Text.Json.Serialization.JsonPropertyName("days_ahead")] public int? DaysAhead { get; set; }
        [System.Text.Json.Serialization.JsonPropertyName("days_behind")] public int? DaysBehind { get; set; }
    }

    private sealed class PeriodArgs
    {
        [System.Text.Json.Serialization.JsonPropertyName("period")] public string? Period { get; set; }
    }

    private sealed class SkuArgs
    {
        [System.Text.Json.Serialization.JsonPropertyName("sku")] public string? Sku { get; set; }
    }

    private async Task<string> HandleTopCustomers(string argsJson, ChatToolContext ctx, CancellationToken ct)
    {
        var args = JsonSerializer.Deserialize<TopCustomersArgs>(argsJson) ?? new TopCustomersArgs();
        return await _read.GetTopCustomersAsync(ctx.TenantId, args.By, args.Limit ?? 10, ct);
    }

    private async Task<string> HandleTopProducts(string argsJson, ChatToolContext ctx, CancellationToken ct)
    {
        var args = Read<TopProductsArgs>(argsJson);
        return await _read.GetTopProductsAsync(ctx.TenantId, args.Days ?? 30, args.Limit ?? 10, ct);
    }

    private static T Read<T>(string argsJson) where T : new() => JsonSerializer.Deserialize<T>(argsJson) ?? new T();

    private sealed record TopProductsArgs
    {
        [JsonPropertyName("days")] public int? Days { get; init; }
        [JsonPropertyName("limit")] public int? Limit { get; init; }
    }

    private sealed record GoodsQueryArgs
    {
        [JsonPropertyName("query")] public string? Query { get; init; }
    }

    private sealed record GoodsOrdersArgs
    {
        [JsonPropertyName("only_open")] public bool? OnlyOpen { get; init; }
    }

    private async Task<string> HandleForecast(string argsJson, ChatToolContext ctx, CancellationToken ct)
    {
        var args = JsonSerializer.Deserialize<ForecastArgs>(argsJson) ?? new ForecastArgs();
        return await _read.ForecastDemandAsync(ctx.TenantId, args.ProductQuery, args.Days ?? 30, ct);
    }

    private async Task<string> HandleUpdateNotes(string argsJson, ChatToolContext ctx, CancellationToken ct)
    {
        var args = JsonSerializer.Deserialize<UpdateNotesArgs>(argsJson) ?? new UpdateNotesArgs();
        if (string.IsNullOrWhiteSpace(args.CustomerIdOrEmail) || string.IsNullOrWhiteSpace(args.Notes))
            return JsonSerializer.Serialize(new { error = "missing_required" });
        return await _write.UpdateCustomerNotesAsync(
            ctx.TenantId, args.CustomerIdOrEmail!, args.Notes!, args.Mode, args.Confirm ?? false, ResolveActorGuid(ctx), ctx.UserEmail, ct, ctx.RequestId);
    }

    private async Task<string> HandleMarkReturned(string argsJson, ChatToolContext ctx, CancellationToken ct)
    {
        var args = JsonSerializer.Deserialize<MarkReturnedArgs>(argsJson) ?? new MarkReturnedArgs();
        if (!Guid.TryParse(args.RentalId, out var rid))
            return JsonSerializer.Serialize(new { error = "invalid_rental_id" });
        return await _write.MarkRentalReturnedAsync(
            ctx.TenantId, rid, args.Condition, args.ReturnNotes, args.Confirm ?? false, ResolveActorGuid(ctx), ctx.UserEmail, ct, ctx.RequestId);
    }

    private async Task<string> HandleSendSms(string argsJson, ChatToolContext ctx, CancellationToken ct)
    {
        var args = JsonSerializer.Deserialize<SendSmsArgs>(argsJson) ?? new SendSmsArgs();
        if (!Guid.TryParse(args.RentalId, out var rid))
            return JsonSerializer.Serialize(new { error = "invalid_rental_id" });
        return await _write.SendReminderSmsAsync(
            ctx.TenantId, rid, args.CustomMessage, args.Confirm ?? false, ResolveActorGuid(ctx), ctx.UserEmail, ct, ctx.RequestId);
    }

    private static Guid? ResolveActorGuid(ChatToolContext ctx) =>
        Guid.TryParse(ctx.UserId, out var parsed) && parsed != Guid.Empty ? parsed : null;

    private sealed class TopCustomersArgs
    {
        [System.Text.Json.Serialization.JsonPropertyName("by")] public string? By { get; set; }
        [System.Text.Json.Serialization.JsonPropertyName("limit")] public int? Limit { get; set; }
    }
    private sealed class ForecastArgs
    {
        [System.Text.Json.Serialization.JsonPropertyName("product_query")] public string? ProductQuery { get; set; }
        [System.Text.Json.Serialization.JsonPropertyName("days")] public int? Days { get; set; }
    }
    private sealed class UpdateNotesArgs
    {
        [System.Text.Json.Serialization.JsonPropertyName("customer_id_or_email")] public string? CustomerIdOrEmail { get; set; }
        [System.Text.Json.Serialization.JsonPropertyName("notes")] public string? Notes { get; set; }
        [System.Text.Json.Serialization.JsonPropertyName("mode")] public string? Mode { get; set; }
        [System.Text.Json.Serialization.JsonPropertyName("confirm")] public bool? Confirm { get; set; }
    }
    private sealed class MarkReturnedArgs
    {
        [System.Text.Json.Serialization.JsonPropertyName("rental_id")] public string? RentalId { get; set; }
        [System.Text.Json.Serialization.JsonPropertyName("condition")] public string? Condition { get; set; }
        [System.Text.Json.Serialization.JsonPropertyName("return_notes")] public string? ReturnNotes { get; set; }
        [System.Text.Json.Serialization.JsonPropertyName("confirm")] public bool? Confirm { get; set; }
    }
    private sealed class SendSmsArgs
    {
        [System.Text.Json.Serialization.JsonPropertyName("rental_id")] public string? RentalId { get; set; }
        [System.Text.Json.Serialization.JsonPropertyName("custom_message")] public string? CustomMessage { get; set; }
        [System.Text.Json.Serialization.JsonPropertyName("confirm")] public bool? Confirm { get; set; }
    }

    private async Task<string> HandleReportBug(string argsJson, ChatToolContext ctx, CancellationToken ct)
    {
        var args = JsonSerializer.Deserialize<ReportBugArgs>(argsJson)
                   ?? new ReportBugArgs { Message = "(brak treści)" };

        var feedback = new UserFeedback
        {
            TenantId = ctx.TenantId,
            UserId = ctx.UserId,
            UserEmail = ctx.UserEmail,
            UserRole = ctx.UserRole,
            CurrentPage = ctx.CurrentPage,
            Type = FeedbackType.Bug,
            Message = $"[severity={args.Severity ?? "medium"}] {args.Message}",
            ContextJson = ctx.ContextJson
        };
        var id = await _feedback.SaveAsync(feedback, ct);
        return JsonSerializer.Serialize(new { saved = true, id, severity = args.Severity ?? "medium" });
    }

    private async Task<string> HandleSubmitFeedback(string argsJson, ChatToolContext ctx, CancellationToken ct)
    {
        var args = JsonSerializer.Deserialize<SubmitFeedbackArgs>(argsJson)
                   ?? new SubmitFeedbackArgs { Message = "(brak treści)" };

        var type = args.Type?.ToLowerInvariant() switch
        {
            "suggestion" => FeedbackType.Suggestion,
            "question" => FeedbackType.Question,
            "praise" => FeedbackType.Praise,
            _ => FeedbackType.General
        };

        var feedback = new UserFeedback
        {
            TenantId = ctx.TenantId,
            UserId = ctx.UserId,
            UserEmail = ctx.UserEmail,
            UserRole = ctx.UserRole,
            CurrentPage = ctx.CurrentPage,
            Type = type,
            Message = args.Message,
            ContextJson = ctx.ContextJson
        };
        var id = await _feedback.SaveAsync(feedback, ct);
        return JsonSerializer.Serialize(new { saved = true, id, type = type.ToString() });
    }

    private sealed class ReportBugArgs
    {
        [System.Text.Json.Serialization.JsonPropertyName("message")] public string Message { get; set; } = string.Empty;
        [System.Text.Json.Serialization.JsonPropertyName("severity")] public string? Severity { get; set; }
    }

    private sealed class SubmitFeedbackArgs
    {
        [System.Text.Json.Serialization.JsonPropertyName("message")] public string Message { get; set; } = string.Empty;
        [System.Text.Json.Serialization.JsonPropertyName("type")] public string? Type { get; set; }
    }
}

/// <summary>Kontekst aktualnego użytkownika przekazywany do tool handlera.</summary>
public sealed class ChatToolContext
{
    public required Guid TenantId { get; init; }
    public string? UserId { get; init; }
    public string? UserEmail { get; init; }
    public string? UserRole { get; init; }
    public string? CurrentPage { get; init; }
    /// <summary>Dodatkowy JSON z kontekstem (historia ostatnich N message itp.).</summary>
    public string? ContextJson { get; init; }
    /// <summary>Unikalny identyfikator pojedynczej tury żądania użytkownika — zapobiega zatwierdzeniu akcji zapisu w tej samej turze.</summary>
    public string RequestId { get; init; } = Guid.NewGuid().ToString("N");
}
