using System.Security.Claims;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;
using SportRental.Infrastructure.Tenancy;

namespace SportRental.Admin.Services.Logging
{
    public class DatabaseAuditLogger : IAuditLogger
    {
        private readonly IDbContextFactory<ApplicationDbContext> _contextFactory;
        private readonly ITenantProvider _tenantProvider;
        private readonly IHttpContextAccessor _httpContextAccessor;
        private readonly UserManager<ApplicationUser> _userManager;
        private readonly ILogger<DatabaseAuditLogger> _logger;
        private readonly AuthenticationStateProvider? _authenticationStateProvider;

        public DatabaseAuditLogger(
            IDbContextFactory<ApplicationDbContext> contextFactory,
            ITenantProvider tenantProvider,
            IHttpContextAccessor httpContextAccessor,
            UserManager<ApplicationUser> userManager,
            ILogger<DatabaseAuditLogger> logger)
            : this(contextFactory, tenantProvider, httpContextAccessor, userManager, logger, authenticationStateProvider: null)
        {
        }

        [ActivatorUtilitiesConstructor]
        public DatabaseAuditLogger(
            IDbContextFactory<ApplicationDbContext> contextFactory,
            ITenantProvider tenantProvider,
            IHttpContextAccessor httpContextAccessor,
            UserManager<ApplicationUser> userManager,
            ILogger<DatabaseAuditLogger> logger,
            AuthenticationStateProvider? authenticationStateProvider)
        {
            _contextFactory = contextFactory;
            _tenantProvider = tenantProvider;
            _httpContextAccessor = httpContextAccessor;
            _userManager = userManager;
            _logger = logger;
            _authenticationStateProvider = authenticationStateProvider;
        }

        public async Task LogAsync(string message, string? action = null, string? entityType = null, Guid? entityId = null, string level = "Info", CancellationToken cancellationToken = default)
        {
            try
            {
                var tenantId = _tenantProvider.GetCurrentTenantId();
                if (tenantId == null || tenantId == Guid.Empty) return;

                var (userId, userGuid) = await ResolveActorAsync();

                using var context = _contextFactory.CreateDbContext();
                context.RequireTenant(tenantId.Value);

                var auditLog = new AuditLog
                {
                    Id = Guid.NewGuid(),
                    TenantId = tenantId.Value,
                    Message = message,
                    Action = action,
                    EntityType = entityType,
                    EntityId = entityId,
                    Level = level,
                    UserId = userId,
                    UserGuid = userGuid,
                    Date = DateTime.UtcNow
                };

                context.AuditLogs.Add(auditLog);
                await context.SaveChangesAsync(cancellationToken);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to write audit log: {Message}", message);
            }
        }

        public async Task LogTenantActionAsync(
            Guid tenantId,
            string action,
            string entityType,
            Guid? entityId,
            string message,
            Guid? actorUserId = null,
            string? actorName = null,
            string level = "Info",
            CancellationToken cancellationToken = default)
        {
            if (tenantId == Guid.Empty) return;

            try
            {
                if (actorUserId is null && string.IsNullOrWhiteSpace(actorName))
                {
                    (actorName, actorUserId) = await ResolveActorAsync();
                }

                using var context = _contextFactory.CreateDbContext();
                context.RequireTenant(tenantId);

                var auditLog = new AuditLog
                {
                    Id = Guid.NewGuid(),
                    TenantId = tenantId,
                    Message = message,
                    Action = action,
                    EntityType = entityType,
                    EntityId = entityId,
                    Level = level,
                    UserId = actorName,
                    UserGuid = actorUserId,
                    Date = DateTime.UtcNow
                };

                context.AuditLogs.Add(auditLog);
                await context.SaveChangesAsync(cancellationToken);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to write tenant audit log: {Message}", message);
            }
        }

        public async Task LogErrorAsync(string message, Exception? exception = null, string? source = null, string severity = "Error", CancellationToken cancellationToken = default)
        {
            try
            {
                var tenantId = _tenantProvider.GetCurrentTenantId();
                if (tenantId == null || tenantId == Guid.Empty) return;

                var (userId, userGuid) = await ResolveActorAsync();

                using var context = _contextFactory.CreateDbContext();
                context.RequireTenant(tenantId.Value);

                var errorLog = new ErrorLog
                {
                    Id = Guid.NewGuid(),
                    TenantId = tenantId.Value,
                    Message = message,
                    StackTrace = exception?.StackTrace,
                    Source = source ?? exception?.Source,
                    Severity = severity,
                    UserId = userId,
                    UserGuid = userGuid,
                    Date = DateTime.UtcNow
                };

                context.ErrorLogs.Add(errorLog);
                await context.SaveChangesAsync(cancellationToken);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to write error log: {Message}", message);
            }
        }

        public async Task LogUserActionAsync(string action, string entityType, Guid entityId, string message, CancellationToken cancellationToken = default)
        {
            await LogAsync(message, action, entityType, entityId, "Info", cancellationToken);
        }

        private async Task<(string? UserId, Guid? UserGuid)> ResolveActorAsync()
        {
            var principal = await ResolvePrincipalAsync();
            if (principal is null)
            {
                return (null, null);
            }

            var identity = principal.Identity;
            var userId = identity?.Name
                ?? principal.FindFirst(ClaimTypes.Email)?.Value
                ?? principal.FindFirst("email")?.Value;

            if (identity is null || (identity.IsAuthenticated != true && string.IsNullOrWhiteSpace(userId)))
            {
                return (userId, null);
            }

            Guid? userGuid = null;
            try
            {
                var user = await _userManager.GetUserAsync(principal);
                if (user is not null && user.Id != Guid.Empty)
                {
                    userGuid = user.Id;
                }
            }
            catch
            {
                // Ignore if UserManager store cannot resolve principal in current scope
            }

            if (userGuid is null)
            {
                var rawClaim = principal.FindFirst(ClaimTypes.NameIdentifier)?.Value
                    ?? principal.FindFirst("sub")?.Value;
                if (Guid.TryParse(rawClaim, out var parsed) && parsed != Guid.Empty)
                {
                    userGuid = parsed;
                }
            }

            return (userId, userGuid);
        }

        private async Task<ClaimsPrincipal?> ResolvePrincipalAsync()
        {
            var httpUser = _httpContextAccessor.HttpContext?.User;
            if (httpUser?.Identity is not null &&
                (httpUser.Identity.IsAuthenticated || !string.IsNullOrWhiteSpace(httpUser.Identity.Name)))
            {
                return httpUser;
            }

            if (_authenticationStateProvider is not null)
            {
                try
                {
#pragma warning disable BL0013 // Scoped audit service queries circuit auth state on demand per log entry.
                    var state = await _authenticationStateProvider.GetAuthenticationStateAsync();
#pragma warning restore BL0013
                    if (state?.User?.Identity?.IsAuthenticated == true)
                    {
                        return state.User;
                    }
                }
                catch
                {
                    // Circuit authentication state may not be initialized outside a Blazor component scope.
                }
            }

            return httpUser;
        }
    }
}
