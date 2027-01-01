using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;
using SportRental.Shared.Time;

namespace SportRental.Admin.Services.Visibility;

public sealed record SearchVisitTotal(SearchSource Source, int Count);

/// <summary>Liczy wejścia w pamięci i co minutę dopisuje sumy do bazy, żeby otwarcie strony nie czekało na zapis.</summary>
public sealed class SearchVisits(IDbContextFactory<ApplicationDbContext> factory, TimeProvider clock, ILogger<SearchVisits> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);
    private const int KeptDays = 400;
    private readonly ConcurrentDictionary<(Guid Shop, DateOnly Day, string Source), int> _waiting = new();
    private DateOnly _cleaned;

    private DateOnly Today => DateOnly.FromDateTime(PolishRentalTime.FromUtc(clock.GetUtcNow().UtcDateTime));

    public void Record(HttpRequest request, Guid? shopId)
    {
        if (HttpMethods.IsGet(request.Method) && SearchSources.Read(request) is { } source)
            _waiting.AddOrUpdate((shopId ?? Guid.Empty, Today, source.Key), 1, (_, count) => count + 1);
    }

    public async Task<IReadOnlyList<SearchVisitTotal>> ReadAsync(Guid shopId, int days, CancellationToken ct = default)
    {
        var from = Today.AddDays(1 - days);
        await using var db = await factory.CreateDbContextAsync(ct);
        db.RequireTenant(shopId);
        var rows = await db.SearchVisits.AsNoTracking().Where(v => v.Day >= from)
            .GroupBy(v => v.Source).Select(g => new { g.Key, Count = g.Sum(v => v.Count) }).ToDictionaryAsync(g => g.Key, g => g.Count, ct);
        return [.. SearchSources.All.Where(s => rows.ContainsKey(s.Key)).Select(s => new SearchVisitTotal(s, rows[s.Key])).OrderByDescending(t => t.Count)];
    }

    internal async Task SaveAsync(CancellationToken ct)
    {
        await using var db = await factory.CreateSystemDbContextAsync(ct);
        foreach (var key in _waiting.Keys)
        {
            if (!_waiting.TryRemove(key, out var count))
                continue;
            try
            {
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO "SearchVisits" ("TenantId", "Day", "Source", "Count") VALUES ({key.Shop}, {key.Day}, {key.Source}, {count})
                    ON CONFLICT ("TenantId", "Day", "Source") DO UPDATE SET "Count" = "SearchVisits"."Count" + EXCLUDED."Count"
                    """, ct);
            }
            catch
            {
                _waiting.AddOrUpdate(key, count, (_, added) => added + count);
                throw;
            }
        }

        if (_cleaned != Today)
        {
            var oldest = Today.AddDays(-KeptDays);
            await db.SearchVisits.Where(v => v.Day < oldest).ExecuteDeleteAsync(ct);
            _cleaned = Today;
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
                await TrySaveAsync(stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        // Własny, krótki limit: przy zamykaniu aplikacji tamten token bywa już anulowany, a sumy z ostatniej minuty warto dopisać.
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await TrySaveAsync(limit.Token);
    }

    private async Task TrySaveAsync(CancellationToken ct)
    {
        if (_waiting.IsEmpty)
            return;
        try
        {
            await SaveAsync(ct);
        }
        catch (Exception ex)
        {
            // Liczniki zostają w pamięci i pójdą za minutę.
            logger.LogWarning(ex, "Nie udało się zapisać liczby wejść");
        }
    }
}
