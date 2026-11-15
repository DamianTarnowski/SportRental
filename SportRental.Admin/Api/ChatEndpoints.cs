using System.Security.Claims;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;
using SportRental.Admin.Services.Chat;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;

namespace SportRental.Admin.Api;

public static class ChatEndpoints
{
    private const string ApiAuthSchemes = $"{JwtBearerDefaults.AuthenticationScheme},Identity.Application";
    private const string StaffRoles = "Owner,Employee,SuperAdmin";

    public static void MapChatEndpoints(this IEndpointRouteBuilder app)
    {
        var chat = app.MapGroup("/api/chat")
            .WithTags("FloatingChat")
            .RequireRateLimiting("ai");

        // POST /api/chat/send — wysyła wiadomość do asystenta z aktualnym kontekstem strony,
        // dostaje odpowiedź (po ewentualnych tool calls). Tylko pracownicy/właściciele/SuperAdmin.
        chat.MapPost("/send", [Authorize(AuthenticationSchemes = ApiAuthSchemes, Roles = StaffRoles)] async (
            ChatSendRequest req,
            ClaimsPrincipal user,
            FloatingChatService session,
            OpenAiChatService openAi,
            ChatToolHandler toolHandler,
            IDbContextFactory<ApplicationDbContext> dbFactory,
            ILogger<OpenAiChatService> logger,
            CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(req.Message))
                return Results.BadRequest(new { error = "Message required" });
            if (req.Message.Length > 8000)
                return Results.BadRequest(new { error = "Wiadomość nie może przekraczać 8000 znaków." });

            var (tenantId, userId, email, role) = ResolveUser(user);
            if (tenantId == Guid.Empty)
                return Results.Forbid();

            if (await IsDemoTenantAsync(dbFactory, tenantId, ct))
            {
                return Results.Ok(new ChatSendResponse
                {
                    Content = "🧪 Tryb demo: zewnętrzne wywołania modelu AI są wyłączone w piaskownicy demonstracyjnej.",
                    Error = "demo_sandbox_disabled"
                });
            }

            // Dolewamy user message do session history (in-memory per scope) — Blazor Server scoped
            // kontekst ma TĘ SAMĄ instancję FloatingChatService dla całej sesji circuit.
            session.AddUserMessage(req.Message);

            var systemPrompt = SystemPromptBuilder.Build(
                userEmail: email,
                userRole: role,
                currentPage: req.CurrentPage,
                chatHistory: session.BuildHistoryForPrompt(10));

            // Ostatnie max 8 wymian z UI history (poza ostatnia wiadomością user która jest w prompt)
            var turns = session.Messages
                .Take(session.Messages.Count - 1)  // bez ostatniego usera (system_prompt go ma)
                .TakeLast(8)
                .Select(m => new ChatTurn(m.Content, m.IsUser))
                .Append(new ChatTurn(req.Message, true))
                .ToList();

            var context = new ChatToolContext
            {
                TenantId = tenantId,
                UserId = userId,
                UserEmail = email,
                UserRole = role,
                CurrentPage = req.CurrentPage,
                ContextJson = req.ContextJson,
                RequestId = Guid.NewGuid().ToString("N")
            };

            var result = await openAi.ChatAsync(
                systemPrompt: systemPrompt,
                history: turns,
                tools: ChatToolDefinitions.All,
                toolHandler: (name, args) => toolHandler.HandleAsync(name, args, context, ct),
                ct: ct);

            session.AddAssistantMessage(result.Content);

            return Results.Ok(new ChatSendResponse
            {
                Content = result.Content,
                ToolsExecuted = result.ToolCallsExecuted.Select(t => t.FunctionName).ToList(),
                Error = result.Error
            });
        });

        // POST /api/chat/clear — wyczyść historię w bieżącej sesji.
        chat.MapPost("/clear", [Authorize(AuthenticationSchemes = ApiAuthSchemes, Roles = StaffRoles)] (FloatingChatService session) =>
        {
            session.Clear();
            return Results.NoContent();
        });

        // GET /api/chat/settings — pobiera globalne settings (pracownicy/właściciele/SuperAdmin).
        chat.MapGet("/settings", [Authorize(AuthenticationSchemes = ApiAuthSchemes, Roles = StaffRoles)] async (
            ChatSettingsService settings,
            CancellationToken ct) =>
        {
            var s = await settings.GetAsync(ct);
            return Results.Ok(new
            {
                defaultModel = s.DefaultModel,
                allowUserModelChoice = s.AllowUserModelChoice,
                allowedModels = OpenAiChatService.AllowedDeployments.ToArray()
            });
        });

        // PUT /api/chat/settings — TYLKO SuperAdmin może zmieniać.
        chat.MapPut("/settings", [Authorize(AuthenticationSchemes = ApiAuthSchemes, Roles = "SuperAdmin")] async (
            ChatSettingsRequest req,
            ClaimsPrincipal user,
            ChatSettingsService settings,
            CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(req.DefaultModel))
                return Results.BadRequest(new { error = "DefaultModel required" });
            try
            {
                var who = user.FindFirst(ClaimTypes.Name)?.Value ?? user.FindFirst(ClaimTypes.Email)?.Value;
                await settings.UpdateAsync(req.DefaultModel, req.AllowUserModelChoice, who, ct);
                return Results.NoContent();
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        // GET /api/chat/tenant-mode — pobiera tryb AI write-actions bieżącego tenanta (Suggest vs AutoExecute).
        chat.MapGet("/tenant-mode", [Authorize(AuthenticationSchemes = ApiAuthSchemes, Roles = StaffRoles)] async (
            ClaimsPrincipal user,
            ChatSettingsService settings,
            CancellationToken ct) =>
        {
            var (tenantId, _, _, _) = ResolveUser(user);
            if (tenantId == Guid.Empty)
                return Results.Forbid();
            var mode = await settings.GetTenantWriteModeAsync(tenantId, ct);
            return Results.Ok(new { tenantId, aiWriteMode = mode.ToString() });
        });

        // PUT /api/chat/tenant-mode — Owner / SuperAdmin zmienia tryb AI write-actions swojego tenanta.
        chat.MapPut("/tenant-mode", [Authorize(AuthenticationSchemes = ApiAuthSchemes, Roles = "Owner,SuperAdmin")] async (
            TenantAiWriteModeRequest req,
            ClaimsPrincipal user,
            ChatSettingsService settings,
            SportRental.Admin.Services.Logging.IAuditLogger audit,
            CancellationToken ct) =>
        {
            var (tenantId, userId, email, _) = ResolveUser(user);
            var targetTenant = tenantId != Guid.Empty ? tenantId : (req.TenantId ?? Guid.Empty);
            if (targetTenant == Guid.Empty || (!user.IsInRole("SuperAdmin") && targetTenant != tenantId))
                return Results.Forbid();

            if (!Enum.TryParse<AiWriteMode>(req.AiWriteMode, ignoreCase: true, out var parsedMode))
                return Results.BadRequest(new { error = "Dozwolone wartości: Suggest, AutoExecute" });

            await settings.UpdateTenantWriteModeAsync(targetTenant, parsedMode, ct);
            var actorGuid = Guid.TryParse(userId, out var uid) ? uid : (Guid?)null;
            await audit.LogTenantActionAsync(
                targetTenant,
                "AiWriteMode.Updated",
                nameof(Tenant),
                targetTenant,
                $"Zmieniono tryb akcji zapisu AI na {parsedMode}",
                actorGuid,
                email,
                cancellationToken: ct);

            return Results.Ok(new { tenantId = targetTenant, aiWriteMode = parsedMode.ToString() });
        });

        // POST /api/chat/feedback — bezpośredni zapis feedbacku personelu/właściciela.
        chat.MapPost("/feedback", [Authorize(AuthenticationSchemes = ApiAuthSchemes, Roles = StaffRoles)] async (
            FeedbackDirectRequest req,
            ClaimsPrincipal user,
            FeedbackService feedback,
            CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(req.Message))
                return Results.BadRequest(new { error = "Message required" });
            if (req.Message.Length > 8000)
                return Results.BadRequest(new { error = "Zgłoszenie nie może przekraczać 8000 znaków." });
            if (!string.IsNullOrWhiteSpace(req.ContextJson))
            {
                if (req.ContextJson.Length > 32_768)
                    return Results.BadRequest(new { error = "ContextJson przekracza dopuszczalny rozmiar." });
                try
                {
                    using var _ = System.Text.Json.JsonDocument.Parse(req.ContextJson);
                }
                catch (System.Text.Json.JsonException)
                {
                    return Results.BadRequest(new { error = "ContextJson musi być poprawnym dokumentem JSON." });
                }
            }

            var (tenantId, userId, email, role) = ResolveUser(user);
            if (tenantId == Guid.Empty)
                return Results.Forbid();

            var entry = new UserFeedback
            {
                TenantId = tenantId,
                UserId = userId,
                UserEmail = email,
                UserRole = role,
                CurrentPage = req.CurrentPage,
                Type = ParseType(req.Type),
                Message = req.Message,
                ContextJson = req.ContextJson
            };
            var id = await feedback.SaveAsync(entry, ct);
            return Results.Ok(new { id });
        });
    }

    private static async Task<bool> IsDemoTenantAsync(
        IDbContextFactory<ApplicationDbContext> dbFactory,
        Guid tenantId,
        CancellationToken ct)
    {
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            return await db.Tenants
                .AsNoTracking()
                .IgnoreQueryFilters()
                .Where(t => t.Id == tenantId)
                .Select(t => t.IsDemo)
                .FirstOrDefaultAsync(ct);
        }
        catch
        {
            return true; // fail-closed: w razie błędu odczytu traktuj jak piaskownicę demo
        }
    }

    private static FeedbackType ParseType(string? raw) => raw?.ToLowerInvariant() switch
    {
        "bug" => FeedbackType.Bug,
        "suggestion" => FeedbackType.Suggestion,
        "question" => FeedbackType.Question,
        "praise" => FeedbackType.Praise,
        _ => FeedbackType.General
    };

    private static (Guid TenantId, string? UserId, string? Email, string? Role) ResolveUser(ClaimsPrincipal user)
    {
        var tenantClaim = user.FindFirst("tenant-id")?.Value;
        if (!Guid.TryParse(tenantClaim, out var tenantId))
            tenantId = Guid.Empty;
        var userId = user.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        var email = user.FindFirst(ClaimTypes.Name)?.Value ?? user.FindFirst(ClaimTypes.Email)?.Value;
        var role = user.FindFirst(ClaimTypes.Role)?.Value;
        return (tenantId, userId, email, role);
    }
}

public sealed class ChatSendRequest
{
    public string Message { get; set; } = string.Empty;
    public string? CurrentPage { get; set; }
    public string? ContextJson { get; set; }
}

public sealed class ChatSendResponse
{
    public string Content { get; set; } = string.Empty;
    public List<string> ToolsExecuted { get; set; } = new();
    public string? Error { get; set; }
}

public sealed class FeedbackDirectRequest
{
    public string Message { get; set; } = string.Empty;
    public string? Type { get; set; }
    public string? CurrentPage { get; set; }
    public string? ContextJson { get; set; }
}

public sealed class ChatSettingsRequest
{
    public string DefaultModel { get; set; } = OpenAiChatService.PrimaryModel;
    public bool AllowUserModelChoice { get; set; } = true;
}

public sealed class TenantAiWriteModeRequest
{
    public Guid? TenantId { get; set; }
    public string AiWriteMode { get; set; } = nameof(SportRental.Infrastructure.Domain.AiWriteMode.Suggest);
}
