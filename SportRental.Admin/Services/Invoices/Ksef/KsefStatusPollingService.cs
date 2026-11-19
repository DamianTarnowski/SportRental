using SportRental.Admin.Services.Concurrency;

namespace SportRental.Admin.Services.Invoices.Ksef;

/// <summary>
/// Cykliczny worker sprawdzający w tle status faktur VAT oczekujących w KSeF 2.0 (<c>KsefStatus == Pending</c>)
/// oraz pobierający oficjalne dokumenty UPO XML do magazynu prywatnego.
/// Chroniony sesyjną blokadą doradczą PostgreSQL (<see cref="IPostgresJobLock"/>).
/// </summary>
public sealed class KsefStatusPollingService(
    IServiceScopeFactory scopeFactory,
    ILogger<KsefStatusPollingService> logger) : BackgroundService
{
    public const string JobLockName = "ksef-status-polling";
    private static readonly TimeSpan PollInterval = TimeSpan.FromMinutes(2);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken);

            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await PollOnceAsync(stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "KsefStatusPollingService error");
                }

                await Task.Delay(PollInterval, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normalne zamknięcie hosta
        }
    }

    internal async Task<int> PollOnceAsync(CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var jobLock = scope.ServiceProvider.GetService<IPostgresJobLock>();
        await using var distributedLock = jobLock is not null
            ? await jobLock.TryAcquireAsync(JobLockName, ct)
            : null;
        if (jobLock is not null && distributedLock is null)
        {
            return 0;
        }

        var submissionService = scope.ServiceProvider.GetRequiredService<IKsefSubmissionService>();
        var updated = await submissionService.PollPendingInvoicesAsync(ct);
        if (updated > 0)
        {
            logger.LogInformation("KsefStatusPollingService: zaktualizowano status {Count} faktur w KSeF 2.0", updated);
        }

        return updated;
    }
}
