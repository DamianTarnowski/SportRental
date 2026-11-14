using System.Collections.Concurrent;
using Microsoft.AspNetCore.SignalR;

namespace SportRental.Admin.Hubs
{
    /// <summary>
    /// Broadcasts rental status notifications both via SignalR (for remote/WASM clients)
    /// and in-process (for InteractiveServer Blazor circuits without loopback HTTP sockets).
    /// </summary>
    public class RentalNotificationService : IRentalNotificationService
    {
        private readonly IHubContext<RentalNotificationHub> _hubContext;
        private readonly ILogger<RentalNotificationService> _logger;
        private readonly ConcurrentDictionary<Guid, ConcurrentDictionary<Guid, Action<RentalStatusChangedEvent>>> _inProcessSubscribers = new();

        public RentalNotificationService(
            IHubContext<RentalNotificationHub> hubContext,
            ILogger<RentalNotificationService> logger)
        {
            _hubContext = hubContext;
            _logger = logger;
        }

        public async Task NotifyRentalStatusChangedAsync(Guid tenantId, RentalStatusChangedEvent evt, CancellationToken ct = default)
        {
            if (tenantId == Guid.Empty)
                return;

            if (_inProcessSubscribers.TryGetValue(tenantId, out var handlers))
            {
                foreach (var handler in handlers.Values)
                {
                    try
                    {
                        handler(evt);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "In-process rental notification subscriber threw for rental {RentalId}", evt.RentalId);
                    }
                }
            }

            var groupName = $"tenant_{tenantId}";
            try
            {
                await _hubContext.Clients.Group(groupName)
                    .SendAsync("RentalStatusChanged", evt, ct);

                _logger.LogDebug(
                    "Sent RentalStatusChanged notification for rental {RentalId} to group {Group}",
                    evt.RentalId, groupName);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex,
                    "Failed to send RentalStatusChanged notification for rental {RentalId}",
                    evt.RentalId);
            }
        }

        public IDisposable Subscribe(Guid tenantId, Action<RentalStatusChangedEvent> handler)
        {
            ArgumentNullException.ThrowIfNull(handler);
            if (tenantId == Guid.Empty)
                return NullSubscription.Instance;

            var subId = Guid.NewGuid();
            var bucket = _inProcessSubscribers.GetOrAdd(tenantId, _ => new ConcurrentDictionary<Guid, Action<RentalStatusChangedEvent>>());
            bucket[subId] = handler;

            return new Subscription(() =>
            {
                if (_inProcessSubscribers.TryGetValue(tenantId, out var map))
                {
                    map.TryRemove(subId, out _);
                }
            });
        }

        private sealed class Subscription(Action onDispose) : IDisposable
        {
            private Action? _onDispose = onDispose;

            public void Dispose() => Interlocked.Exchange(ref _onDispose, null)?.Invoke();
        }

        private sealed class NullSubscription : IDisposable
        {
            public static readonly NullSubscription Instance = new();
            public void Dispose() { }
        }
    }
}
