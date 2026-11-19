using SportRental.Admin.Services.Concurrency;
using SportRental.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace SportRental.Admin.Services.Holds
{
    public class ExpiredHoldsCleaner : BackgroundService
    {
        public const string JobLockName = "expired-holds-cleaner";

        private readonly IServiceScopeFactory _scopeFactory;
        private readonly ILogger<ExpiredHoldsCleaner> _logger;

        public ExpiredHoldsCleaner(IServiceScopeFactory scopeFactory, ILogger<ExpiredHoldsCleaner> logger)
        {
            _scopeFactory = scopeFactory;
            _logger = logger;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            try
            {
                while (!stoppingToken.IsCancellationRequested)
                {
                    try
                    {
                        await CleanExpiredHoldsOnceAsync(stoppingToken);
                    }
                    catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                    {
                        break;
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "ExpiredHoldsCleaner error");
                    }

                    await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                // Normalne zamknięcie hosta
            }
        }

        internal async Task<int> CleanExpiredHoldsOnceAsync(CancellationToken ct)
        {
            using var scope = _scopeFactory.CreateScope();
            var jobLock = scope.ServiceProvider.GetService<IPostgresJobLock>();
            await using var distributedLock = jobLock is not null
                ? await jobLock.TryAcquireAsync(JobLockName, ct)
                : null;
            if (jobLock is not null && distributedLock is null)
            {
                return 0;
            }

            var dbFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<ApplicationDbContext>>();
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            db.EnableSystemCrossTenantAccess();
            var now = DateTime.UtcNow;

            int deletedCount;
            if (db.Database.IsRelational())
            {
                deletedCount = await db.ReservationHolds
                    .IgnoreQueryFilters()
                    .Where(h => h.ExpiresAtUtc <= now)
                    .ExecuteDeleteAsync(ct);
            }
            else
            {
                var expired = await db.ReservationHolds
                    .IgnoreQueryFilters()
                    .Where(h => h.ExpiresAtUtc <= now)
                    .ToListAsync(ct);
                deletedCount = expired.Count;
                if (deletedCount > 0)
                {
                    db.ReservationHolds.RemoveRange(expired);
                    await db.SaveChangesAsync(ct);
                }
            }

            if (deletedCount > 0)
            {
                _logger.LogInformation("ExpiredHoldsCleaner: removed {Count} holds", deletedCount);
            }

            return deletedCount;
        }
    }
}
