namespace SportRental.Admin.Hubs
{
    /// <summary>
    /// Service for broadcasting and subscribing to tenant-scoped rental status change notifications.
    /// </summary>
    public interface IRentalNotificationService
    {
        /// <summary>
        /// Notifies all SignalR and in-process subscribers in a tenant group about a rental status change.
        /// </summary>
        Task NotifyRentalStatusChangedAsync(Guid tenantId, RentalStatusChangedEvent evt, CancellationToken ct = default);

        /// <summary>
        /// Subscribes an in-process Blazor circuit handler to status updates for a specific tenant.
        /// </summary>
        IDisposable Subscribe(Guid tenantId, Action<RentalStatusChangedEvent> handler);
    }
}
