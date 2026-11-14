using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.AI;
using SportRental.Admin.Services.Ai;
using SportRental.Admin.Services.Chat;
using Ziarno;

namespace SportRental.Admin.Api;

/// <summary>
/// Endpointy dla trybu głosowego floating chat (<c>Ziarno</c> Realtime Browser + WebRTC):
/// - <c>/api/realtime/session</c> — wystawia krótkotrwały klucz klienta przez <see cref="IZiarno.RealtimeBrowser"/>.
/// - <c>/api/realtime/function/{name}</c> — odbiera wywołania narzędzi z kanału danych WebRTC.
/// </summary>
public static class RealtimeEndpoints
{
    private const string ApiAuthSchemes = $"{JwtBearerDefaults.AuthenticationScheme},Identity.Application";

    public static void MapRealtimeEndpoints(this IEndpointRouteBuilder app)
    {
        var rt = app.MapGroup("/api/realtime").WithTags("FloatingChatVoice");

        rt.MapPost("/session", [Authorize(AuthenticationSchemes = ApiAuthSchemes)] async (
            IZiarno ziarno,
            ZiarnoAiAvailability availability,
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

            var (tenantId, _, email, role) = ResolveUser(user);
            if (tenantId == Guid.Empty)
                return Results.Forbid();

            var deployment = SportRentalZiarnoConfiguration.NormalizeRealtimeDeployment(config["OpenAI:RealtimeDeployment"]);
            var taskName = SportRentalZiarnoConfiguration.RealtimeTask(deployment);
            var instructions = SystemPromptBuilder.Build(
                userEmail: email,
                userRole: role,
                currentPage: "/admin",
                chatHistory: null);

            try
            {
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

        rt.MapPost("/function/{name}", [Authorize(AuthenticationSchemes = ApiAuthSchemes)] async (
            string name,
            HttpRequest request,
            ChatToolHandler toolHandler,
            ClaimsPrincipal user,
            ILogger<Program> logger,
            CancellationToken ct) =>
        {
            var (tenantId, userId, email, role) = ResolveUser(user);
            if (tenantId == Guid.Empty)
                return Results.Forbid();

            string argsJson;
            using (var reader = new StreamReader(request.Body))
                argsJson = await reader.ReadToEndAsync(ct);
            if (string.IsNullOrWhiteSpace(argsJson))
                argsJson = "{}";

            var ctx = new ChatToolContext
            {
                TenantId = tenantId,
                UserId = userId,
                UserEmail = email,
                UserRole = role,
                CurrentPage = request.Headers["X-Current-Page"].ToString()
            };

            try
            {
                var result = await toolHandler.HandleAsync(name, argsJson, ctx, ct);
                return Results.Ok(new { result });
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Realtime function {Name} failed", name);
                return Results.Ok(new { result = JsonSerializer.Serialize(new { error = ex.Message }) });
            }
        });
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
