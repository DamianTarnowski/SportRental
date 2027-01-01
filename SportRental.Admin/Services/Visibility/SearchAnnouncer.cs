using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using SportRental.Admin.Services.Concurrency;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;

namespace SportRental.Admin.Services.Visibility;

/// <summary>
/// Zgłasza nowe, zmienione i usunięte strony przez IndexNow. Dzięki temu Bing, a za nim Copilot, dowiaduje się o nich
/// po kilkunastu minutach. Google nie bierze w tym udziału i czyta sitemap.xml.
/// Działa dopiero po ustawieniu klucza, więc testy i kopie aplikacji niczego nie wysyłają.
/// </summary>
public sealed class SearchAnnouncer(
    IServiceScopeFactory scopes, IHttpClientFactory http, IConfiguration configuration, IHostEnvironment environment, ILogger<SearchAnnouncer> logger) : BackgroundService
{
    internal const string KeySetting = "Search:IndexNowKey";
    internal const string ClientName = "indexnow";
    private const int BatchSize = 1000;
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan AfterRefusal = TimeSpan.FromHours(6);

    /// <summary>Klucz jest publiczny: potwierdza tylko, że zgłoszenie wysłał właściciel domeny.</summary>
    internal static string? Key(IConfiguration configuration) =>
        configuration[KeySetting]?.Trim() is { Length: >= 8 and <= 128 } key && key.All(c => char.IsAsciiLetterOrDigit(c) || c == '-') ? key : null;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (Key(configuration) is null || !ClientAppUrlResolver.TryResolveSecurityBaseUrl(configuration, environment, out _))
            return;
        try
        {
            // Plik z kluczem musi już być dostępny pod nową wersją strony.
            await Task.Delay(TimeSpan.FromMinutes(3), stoppingToken);
            while (true)
            {
                var accepted = true;
                try
                {
                    accepted = await RunOnceAsync(stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
                {
                    logger.LogWarning(ex, "Nie udało się zgłosić zmian wyszukiwarkom");
                }
                await Task.Delay(accepted ? Interval : AfterRefusal, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    internal async Task<bool> RunOnceAsync(CancellationToken ct)
    {
        if (Key(configuration) is not { } key || !ClientAppUrlResolver.TryResolveSecurityBaseUrl(configuration, environment, out var site))
            return true;
        site = site.TrimEnd('/');
        await using var scope = scopes.CreateAsyncScope();
        await using var held = await scope.ServiceProvider.GetRequiredService<IPostgresJobLock>().TryAcquireAsync("search-announcer", ct);
        if (held is null)
            return true;

        await using var db = scope.ServiceProvider.GetRequiredService<IDbContextFactory<ApplicationDbContext>>().CreateSystemDbContext();
        var current = (await SearchIndex.ReadAsync(db, ct)).Where(page => page.Announce).ToDictionary(page => page.Path, page => page.Fingerprint);
        var sent = await db.SearchPings.ToDictionaryAsync(p => p.Path, ct);
        var changed = current.Where(page => !sent.TryGetValue(page.Key, out var known) || known.Fingerprint != page.Value).Select(page => page.Key)
            .Concat(sent.Keys.Where(path => !current.ContainsKey(path))).Take(BatchSize).ToList();
        if (changed.Count == 0)
            return true;

        using var client = http.CreateClient(ClientName);
        using var response = await client.PostAsJsonAsync("https://api.indexnow.org/indexnow", new
        {
            host = new Uri(site).Host, key, keyLocation = $"{site}/{key}.txt", urlList = changed.Select(path => $"{site}{path}").ToArray()
        }, ct);
        if (!response.IsSuccessStatusCode)
        {
            logger.LogWarning("IndexNow odrzucił zgłoszenie {Count} stron: {Status}", changed.Count, (int)response.StatusCode);
            return false;
        }

        foreach (var path in changed)
        {
            var known = sent.GetValueOrDefault(path);
            if (!current.TryGetValue(path, out var fingerprint))
                db.SearchPings.Remove(known!);
            else if (known is not null)
                (known.Fingerprint, known.SentAtUtc) = (fingerprint, DateTime.UtcNow);
            else
                db.SearchPings.Add(new SearchPing { Path = path, Fingerprint = fingerprint, SentAtUtc = DateTime.UtcNow });
        }
        await db.SaveChangesAsync(ct);
        logger.LogInformation("Zgłoszono wyszukiwarkom {Count} stron", changed.Count);
        return true;
    }
}
