using System.Security.Claims;
using System.Text.Json;
using Kombajn.AspNetCore;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using SportRental.Admin.Services.Ai;
using SportRental.Admin.Services.Chat;
using SportRental.Infrastructure.Data;
using Ziarno;
using Ziarno.Blazor;
using Ziarno.Budgets;

namespace SportRental.Admin.Api;

/// <summary>
/// Endpointy dla trybu głosowego floating chat (<c>Ziarno</c> Realtime Browser + WebRTC):
/// - <c>/api/realtime/session</c> — wystawia krótkotrwały klucz klienta przez <see cref="IZiarno.RealtimeBrowser"/>.
/// - <c>/api/realtime/function/{name}</c> — odbiera wywołania narzędzi z kanału danych WebRTC.
/// </summary>
public static class RealtimeEndpoints
{
    private const string ApiAuthSchemes = $"{JwtBearerDefaults.AuthenticationScheme},Identity.Application";
    private const string StaffRoles = "Owner,Employee,SuperAdmin";

    public static void MapRealtimeEndpoints(this IEndpointRouteBuilder app)
    {
        var rt = app.MapGroup("/api/realtime")
            .WithTags("FloatingChatVoice")
            .RequireRateLimiting("ai");

        rt.MapPost("/session", [Authorize(AuthenticationSchemes = ApiAuthSchemes, Roles = StaffRoles)] async (
            IZiarno ziarno,
            ZiarnoAiAvailability availability,
            SportRentalZiarnoStoreHolder ziarnoStore,
            KombajnErrorReporter errorReporter,
            IDbContextFactory<ApplicationDbContext> dbFactory,
            IConfiguration config,
            ClaimsPrincipal user,
            ILogger<Program> logger,
            CancellationToken ct) =>
        {
            if (!availability.IsRealtimeConfigured)
            {
                logger.LogWarning("Realtime endpoint/apikey nieustawione — sekrety w KV?");
                return Results.Problem("Realtime nie skonfigurowany", statusCode: 503);
            }

            var (tenantId, userId, email, role) = ResolveUser(user);
            if (tenantId == Guid.Empty)
                return Results.Forbid();

            if (await IsDemoTenantAsync(dbFactory, tenantId, ct))
                return Results.Problem("Sesje głosowe AI są wyłączone w piaskownicy demonstracyjnej.", statusCode: StatusCodes.Status403Forbidden);

            var deployment = SportRentalZiarnoConfiguration.NormalizeRealtimeDeployment(config["OpenAI:RealtimeDeployment"]);
            var taskName = SportRentalZiarnoConfiguration.RealtimeTask(deployment);
            var instructions = SystemPromptBuilder.Build(
                userEmail: email,
                userRole: role,
                currentPage: "/admin",
                chatHistory: null);

            var subject = new BudgetSubject(tenantId.ToString("D"), userId);
            using var budgetScope = LlmBudget.For(subject);
            using var operationScope = AiOperationScope.Begin("realtime-voice-session", version: "ziarno-50-v1");

            try
            {
                // Weryfikacja budżetu wypożyczalni przed otwarciem sesji WebRTC (rezerwacja minimalna 0 USD blokuje wyczerpany limit).
                var probeReservation = await ziarnoStore.ActiveBudget.ReserveAsync(
                    new BudgetRequest(subject, taskName, deployment, 0m, "USD"),
                    ct);
                await ziarnoStore.ActiveBudget.SettleAsync(probeReservation, 0m, CancellationToken.None);

#pragma warning disable MEAI001
                var sessionOptions = new RealtimeSessionOptions
                {
                    SessionKind = RealtimeSessionKind.Conversation,
                    Instructions = instructions,
                    Voice = config["OpenAI:RealtimeVoice"] ?? "alloy",
                    Tools = ChatToolDefinitions.AllDeclarations.ToList()
                };

                var secret = await ziarno
                    .RealtimeBrowser(taskName)
                    .CreateClientSecretAsync(sessionOptions, cancellationToken: ct);
#pragma warning restore MEAI001

                return Results.Ok(new
                {
                    client_secret = new
                    {
                        value = secret.Token,
                        expires_at = secret.ExpiresAt.ToUnixTimeSeconds()
                    },
                    model = secret.ModelId,
                    webrtc_url = secret.ConnectUrl.AbsoluteUri
                });
            }
            catch (LlmException ex) when (ex.Kind == LlmErrorKind.BudgetExceeded)
            {
                var msg = ZiarnoBudgetMessages.FormatPolishMessage(ex);
                errorReporter.ReportRefusal("ai.budget.exceeded", msg);
                return Results.Problem(msg, statusCode: StatusCodes.Status429TooManyRequests);
            }
            catch (LlmException ex)
            {
                logger.LogError(ex, "Ziarno Realtime session create failed for task {Task}", taskName);
                return Results.Problem("Realtime session error", statusCode: 502);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Realtime session exception for task {Task}", taskName);
                return Results.Problem("Realtime session exception", statusCode: 500);
            }
        });

        rt.MapPost("/function/{name}", [Authorize(AuthenticationSchemes = ApiAuthSchemes, Roles = StaffRoles)] async (
            string name,
            HttpRequest request,
            ChatToolHandler toolHandler,
            IDbContextFactory<ApplicationDbContext> dbFactory,
            ClaimsPrincipal user,
            ILogger<Program> logger,
            CancellationToken ct) =>
        {
            const int MaxArgsChars = 65_536;

            var (tenantId, userId, email, role) = ResolveUser(user);
            if (tenantId == Guid.Empty)
                return Results.Forbid();

            if (await IsDemoTenantAsync(dbFactory, tenantId, ct))
                return Results.Problem("Sesje głosowe AI są wyłączone w piaskownicy demonstracyjnej.", statusCode: StatusCodes.Status403Forbidden);

            if (request.ContentLength is > MaxArgsChars * 4)
                return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);

            string argsJson;
            using (var reader = new StreamReader(request.Body))
            {
                var buffer = new char[4096];
                var sb = new System.Text.StringBuilder();
                int read;
                while ((read = await reader.ReadAsync(buffer.AsMemory(), ct)) > 0)
                {
                    if (sb.Length + read > MaxArgsChars)
                        return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
                    sb.Append(buffer, 0, read);
                }
                argsJson = sb.ToString();
            }
            if (string.IsNullOrWhiteSpace(argsJson))
                argsJson = "{}";

            using var pageCtx = new ZiarnoPageContextService();
            var rawHeaderPage = request.Headers["X-Current-Page"].ToString();
            if (!string.IsNullOrWhiteSpace(rawHeaderPage))
            {
                pageCtx.SetRoute(rawHeaderPage);
            }

            var ctx = new ChatToolContext
            {
                TenantId = tenantId,
                UserId = userId,
                UserEmail = email,
                UserRole = role,
                CurrentPage = pageCtx.CurrentRoute,
                RequestId = Guid.NewGuid().ToString("N")
            };

            try
            {
                using var opScope = AiOperationScope.Begin("realtime-tool-call", version: "ziarno-50-v1");
                var result = await toolHandler.ExecuteWithToolboxAsync(name, argsJson, ctx, guard: null, ct);
                return Results.Ok(new { result });
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Realtime function {Name} failed", name);
                return Results.Ok(new { result = JsonSerializer.Serialize(new { error = "tool_execution_failed" }) });
            }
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
            return true;
        }
    }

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
