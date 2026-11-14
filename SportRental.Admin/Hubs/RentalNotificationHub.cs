using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.SignalR;
using SportRental.Shared.Identity;

namespace SportRental.Admin.Hubs
{
    /// <summary>
    /// SignalR hub for real-time rental status notifications.
    /// Requires authentication (Identity cookie or JWT Bearer) and verifies that callers
    /// can only subscribe to their own tenant group (unless authenticated as SuperAdmin).
    /// </summary>
    [Authorize(AuthenticationSchemes = $"{JwtBearerDefaults.AuthenticationScheme},Identity.Application")]
    public class RentalNotificationHub : Hub
    {
        private readonly ILogger<RentalNotificationHub> _logger;

        public RentalNotificationHub(ILogger<RentalNotificationHub> logger)
        {
            _logger = logger;
        }

        /// <summary>
        /// Client joins a tenant-specific group to receive notifications for that tenant only.
        /// </summary>
        public async Task JoinTenantGroup(string tenantId)
        {
            var validatedTenantId = AuthorizeTenantGroupAccess(tenantId);
            await Groups.AddToGroupAsync(Context.ConnectionId, $"tenant_{validatedTenantId}");
            _logger.LogDebug("Client {ConnectionId} joined tenant group {TenantId}", Context.ConnectionId, validatedTenantId);
        }

        /// <summary>
        /// Client leaves a tenant-specific group.
        /// </summary>
        public async Task LeaveTenantGroup(string tenantId)
        {
            var validatedTenantId = AuthorizeTenantGroupAccess(tenantId);
            await Groups.RemoveFromGroupAsync(Context.ConnectionId, $"tenant_{validatedTenantId}");
            _logger.LogDebug("Client {ConnectionId} left tenant group {TenantId}", Context.ConnectionId, validatedTenantId);
        }

        public override async Task OnDisconnectedAsync(Exception? exception)
        {
            _logger.LogDebug("Client {ConnectionId} disconnected", Context.ConnectionId);
            await base.OnDisconnectedAsync(exception);
        }

        private Guid AuthorizeTenantGroupAccess(string rawTenantId)
        {
            if (!Guid.TryParse(rawTenantId, out var requestedTenantId) || requestedTenantId == Guid.Empty)
            {
                throw new HubException("Nieprawidłowy identyfikator wypożyczalni.");
            }

            var user = Context.User;
            if (user?.Identity?.IsAuthenticated != true)
            {
                throw new HubException("Wymagane uwierzytelnienie.");
            }

            if (user.IsInRole(RoleNames.SuperAdmin))
            {
                return requestedTenantId;
            }

            var claimValue = user.FindFirst("tenant-id")?.Value;
            if (!Guid.TryParse(claimValue, out var callerTenantId) || callerTenantId == Guid.Empty || callerTenantId != requestedTenantId)
            {
                _logger.LogWarning(
                    "SignalR tenant group access denied for connection {ConnectionId}: callerTenant={CallerTenant}, requestedTenant={RequestedTenant}",
                    Context.ConnectionId,
                    claimValue ?? "(none)",
                    requestedTenantId);
                throw new HubException("Brak dostępu do powiadomień wybranej wypożyczalni.");
            }

            return requestedTenantId;
        }
    }

    /// <summary>
    /// DTO for rental status change notification
    /// </summary>
    public record RentalStatusChangedEvent(
        Guid RentalId,
        string NewStatus,
        bool IsSmsConfirmed,
        bool IsSmsConfirmationSent,
        DateTime ChangedAtUtc
    );
}
