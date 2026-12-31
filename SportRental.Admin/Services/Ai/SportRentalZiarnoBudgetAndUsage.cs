using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SportRental.Admin.Services.Logging;
using SportRental.Admin.Services.Time;
using SportRental.Infrastructure.Data;
using Ziarno;
using Ziarno.Budgets;
using Ziarno.Tools;
using Ziarno.Usage.PostgreSql;

namespace SportRental.Admin.Services.Ai;

/// <summary>
/// Wynik anonimizacji danych osobowych użytkownika w rejestrach Ziarna (RODO — D123 pkt 9b, D124):
/// zeruje <c>user_id</c> w <c>ziarno_usage.llm_usage</c> oraz usuwa liczniki i aktywne rezerwacje osoby
/// z <c>ziarno_usage.llm_budget_*</c>, zachowując nienaruszone wydatki i limity firmy (tenanta).
/// </summary>
public sealed record ZiarnoUserAnonymizationResult(
    long UsageRecordsAnonymized,
    int BudgetCountersRemoved,
    int BudgetReservationsRemoved);

/// <summary>
/// Zarządza wieloinstancyjnym ledgerem zużycia (<see cref="PostgresUsageSink"/>) oraz budżetem kosztów LLM
/// (<see cref="PostgresLlmBudget"/> w strefie <c>Europe/Warsaw</c>) w bazie PostgreSQL aplikacji.
/// W testach jednostkowych bez prawdziwego połączenia PostgreSQL (<c>__test_placeholder__</c>)
/// przełącza się bezpiecznie na <see cref="InMemoryLlmBudget"/>, aby walidacja kontenera DI nie otwierała gniazda TCP.
/// </summary>
public sealed class SportRentalZiarnoStoreHolder : IAsyncDisposable, IDisposable
{
    private int _disposed;
    public const decimal DefaultTenantDailyUsd = 5.00m;
    public const decimal DefaultTenantMonthlyUsd = 50.00m;
    public const decimal DefaultUserDailyUsd = 2.50m;
    public const decimal DefaultUserMonthlyUsd = 25.00m;
    public const string DefaultSchema = "ziarno_usage";

    private readonly PostgresUsageSink? _usageSink;
    private readonly PostgresLlmBudget? _postgresBudget;
    private readonly InMemoryLlmBudget? _inMemoryBudget;
    private readonly BudgetLimits _defaultLimits;

    public SportRentalZiarnoStoreHolder(
        IConfiguration configuration,
        IServiceProvider serviceProvider,
        TimeProvider timeProvider,
        ILoggerFactory loggerFactory,
        IHostEnvironment? environment = null)
    {
        var schema = configuration["Ziarno:Usage:Schema"]?.Trim();
        if (string.IsNullOrWhiteSpace(schema))
        {
            schema = DefaultSchema;
        }

        _defaultLimits = new BudgetLimits(
            TenantDaily: ParseLimit(configuration["Ziarno:Budget:TenantDailyUsd"], DefaultTenantDailyUsd),
            TenantMonthly: ParseLimit(configuration["Ziarno:Budget:TenantMonthlyUsd"], DefaultTenantMonthlyUsd),
            UserDaily: ParseLimit(configuration["Ziarno:Budget:UserDailyUsd"], DefaultUserDailyUsd),
            UserMonthly: ParseLimit(configuration["Ziarno:Budget:UserMonthlyUsd"], DefaultUserMonthlyUsd));

        var cacheSeconds = configuration.GetValue<int?>("Ziarno:Budget:SubjectLimitsCacheSeconds") ?? 30;
        var cacheDuration = cacheSeconds <= 0 ? TimeSpan.Zero : TimeSpan.FromSeconds(cacheSeconds);

        Func<BudgetSubject, CancellationToken, ValueTask<BudgetLimits?>> subjectLimits =
            async (subject, ct) => await ResolveSubjectLimitsAsync(serviceProvider, subject, _defaultLimits, ct).ConfigureAwait(false);

        var connectionString = configuration.GetConnectionString("DefaultConnection");
        if (HasRealPostgresConnection(connectionString))
        {
            var flushMs = configuration.GetValue<int?>("Ziarno:Usage:FlushIntervalMs")
                ?? (environment?.IsEnvironment("Testing") == true ? 150 : 2000);

            _usageSink = new PostgresUsageSink(
                new PostgresUsageOptions
                {
                    ConnectionString = connectionString!,
                    Schema = schema,
                    FlushInterval = TimeSpan.FromMilliseconds(Math.Clamp(flushMs, 20, 60_000)),
                },
                loggerFactory.CreateLogger("Ziarno.Usage"));

            _postgresBudget = new PostgresLlmBudget(
                new PostgresBudgetOptions
                {
                    ConnectionString = connectionString!,
                    Schema = schema,
                    Limits = _defaultLimits,
                    SubjectLimits = subjectLimits,
                    SubjectLimitsCacheDuration = cacheDuration,
                    TimeZone = PolishTimeZone.Instance,
                    FailOpen = configuration.GetValue<bool?>("Ziarno:Budget:FailOpen") ?? false,
                },
                timeProvider,
                loggerFactory.CreateLogger("Ziarno.Budget"));
        }
        else
        {
            _inMemoryBudget = new InMemoryLlmBudget(_defaultLimits, timeProvider)
            {
                SubjectLimits = subjectLimits,
                SubjectLimitsCacheDuration = cacheDuration,
            };
        }
    }

    public bool IsPostgresBacked => _usageSink is not null && _postgresBudget is not null;

    public BudgetLimits DefaultLimits => _defaultLimits;

    public PostgresUsageSink? UsageSink => _usageSink;

    public PostgresLlmBudget? PostgresBudget => _postgresBudget;

    public ILlmBudget ActiveBudget => (ILlmBudget?)_postgresBudget ?? _inMemoryBudget!;

    public static bool HasRealPostgresConnection(string? connectionString) =>
        !string.IsNullOrWhiteSpace(connectionString) &&
        !connectionString.Contains("__test_placeholder__", StringComparison.Ordinal);

    /// <summary>
    /// Idempotentnie zakłada schemat i tabele <c>ziarno_usage</c> pod blokadą doradczą PostgreSQL (D295/D299/D304).
    /// </summary>
    public async Task EnsureCreatedAsync(CancellationToken ct = default)
    {
        if (_usageSink is not null)
        {
            await _usageSink.EnsureCreatedAsync(ct).ConfigureAwait(false);
        }

        if (_postgresBudget is not null)
        {
            await _postgresBudget.EnsureCreatedAsync(ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Natychmiast unieważnia zbuforowane limity budżetu AI danego tenanta (i jego pracowników) po zapisie w panelu.
    /// </summary>
    public void InvalidateTenantLimits(Guid tenantId)
    {
        if (tenantId == Guid.Empty)
        {
            _postgresBudget?.InvalidateLimits();
            _inMemoryBudget?.InvalidateLimits();
            return;
        }

        var subject = new BudgetSubject(tenantId.ToString("D"));
        _postgresBudget?.InvalidateLimits(subject);
        _inMemoryBudget?.InvalidateLimits(subject);
    }

    public async Task<(decimal Today, decimal ThisMonth)> GetTenantSpentAsync(Guid tenantId, CancellationToken ct = default)
    {
        var key = tenantId.ToString("D");
        if (_postgresBudget is not null)
        {
            return await _postgresBudget.SpentAsync(key, ct).ConfigureAwait(false);
        }

        return _inMemoryBudget?.Spent(key) ?? (0m, 0m);
    }

    public async Task<(decimal Today, decimal ThisMonth)> GetUserSpentAsync(Guid tenantId, string userId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(userId))
        {
            return (0m, 0m);
        }

        var key = tenantId.ToString("D");
        if (_postgresBudget is not null)
        {
            return await _postgresBudget.SpentAsync(key, userId, ct).ConfigureAwait(false);
        }

        return _inMemoryBudget?.Spent(key, userId) ?? (0m, 0m);
    }

    public async Task<IReadOnlyList<UsageTotals>> GetTenantUsageByModelAsync(
        Guid tenantId,
        DateTimeOffset from,
        DateTimeOffset to,
        bool flushFirst = false,
        CancellationToken ct = default)
    {
        if (_usageSink is null)
        {
            return [];
        }

        if (flushFirst)
        {
            await _usageSink.FlushAsync(ct).ConfigureAwait(false);
        }

        return await _usageSink.ByModelAsync(tenantId.ToString("D"), from, to, ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<UsageTotals>> GetTenantUsageByDayAsync(
        Guid tenantId,
        DateTimeOffset from,
        DateTimeOffset to,
        bool flushFirst = false,
        CancellationToken ct = default)
    {
        if (_usageSink is null)
        {
            return [];
        }

        if (flushFirst)
        {
            await _usageSink.FlushAsync(ct).ConfigureAwait(false);
        }

        return await _usageSink.ByDayAsync(tenantId.ToString("D"), from, to, ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<UsageTotals>> GetGlobalUsageByTenantAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        bool flushFirst = false,
        CancellationToken ct = default)
    {
        if (_usageSink is null)
        {
            return [];
        }

        if (flushFirst)
        {
            await _usageSink.FlushAsync(ct).ConfigureAwait(false);
        }

        return await _usageSink.ByTenantAsync(from, to, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// RODO (D123 pkt 9b, D124): usuwa identyfikator użytkownika z rejestru zużycia oraz liczniki osoby z budżetu,
    /// pozostawiając koszty przypisane do wypożyczalni (tenanta) bez zmian.
    /// </summary>
    public async Task<ZiarnoUserAnonymizationResult> AnonymizeUserAsync(
        string? tenantId,
        string userId,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(userId))
        {
            return new ZiarnoUserAnonymizationResult(0, 0, 0);
        }

        long usageRows = 0;
        if (_usageSink is not null)
        {
            usageRows = await _usageSink.AnonymizeUserAsync(tenantId, userId, ct).ConfigureAwait(false);
        }

        if (_postgresBudget is not null)
        {
            var budgetRes = await _postgresBudget.AnonymizeUserAsync(tenantId, userId, ct).ConfigureAwait(false);
            return new ZiarnoUserAnonymizationResult(usageRows, budgetRes.Counters, budgetRes.Reservations);
        }

        var memRemoved = _inMemoryBudget?.AnonymizeUser(tenantId, userId) ?? 0;
        return new ZiarnoUserAnonymizationResult(usageRows, memRemoved, 0);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        if (_usageSink is not null)
        {
            await _usageSink.DisposeAsync().ConfigureAwait(false);
        }

        if (_postgresBudget is not null)
        {
            await _postgresBudget.DisposeAsync().ConfigureAwait(false);
        }
    }

    public void Dispose() =>
        DisposeAsync().AsTask().GetAwaiter().GetResult();

    private static async ValueTask<BudgetLimits?> ResolveSubjectLimitsAsync(
        IServiceProvider rootProvider,
        BudgetSubject subject,
        BudgetLimits defaults,
        CancellationToken ct)
    {
        if (!Guid.TryParse(subject.Tenant, out var tenantId) || tenantId == Guid.Empty)
        {
            return defaults;
        }

        var dbFactory = rootProvider.GetService<IDbContextFactory<ApplicationDbContext>>();
        if (dbFactory is null)
        {
            return defaults;
        }

        await using var db = await dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var row = await db.Tenants
            .AsNoTracking()
            .IgnoreQueryFilters()
            .Where(t => t.Id == tenantId)
            .Select(t => new { t.AiDailyBudgetUsd, t.AiMonthlyBudgetUsd })
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        if (row is null)
        {
            return defaults;
        }

        var daily = row.AiDailyBudgetUsd ?? defaults.TenantDaily;
        var monthly = row.AiMonthlyBudgetUsd ?? defaults.TenantMonthly;

        // Jeżeli właściciel obniżył limit firmy poniżej domyślnego limitu użytkownika, przycinamy także limit osoby.
        var userDaily = defaults.UserDaily.HasValue && daily.HasValue
            ? Math.Min(defaults.UserDaily.Value, daily.Value)
            : defaults.UserDaily;
        var userMonthly = defaults.UserMonthly.HasValue && monthly.HasValue
            ? Math.Min(defaults.UserMonthly.Value, monthly.Value)
            : defaults.UserMonthly;

        return new BudgetLimits(
            TenantDaily: daily,
            TenantMonthly: monthly,
            UserDaily: userDaily,
            UserMonthly: userMonthly);
    }

    private static decimal? ParseLimit(string? raw, decimal fallback)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return fallback;
        }

        if (string.Equals(raw.Trim(), "unlimited", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(raw.Trim(), "none", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return decimal.TryParse(raw.Trim(), NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed) && parsed >= 0m
            ? parsed
            : fallback;
    }
}

/// <summary>Adapter przekazujący rekordy zużycia do <see cref="PostgresUsageSink"/> (gdy skonfigurowano PostgreSQL).</summary>
public sealed class SportRentalPostgresUsageSinkAdapter(SportRentalZiarnoStoreHolder holder) : ILlmUsageSink
{
    public ValueTask RecordAsync(LlmUsageRecord record, CancellationToken cancellationToken) =>
        holder.UsageSink is { } sink ? sink.RecordAsync(record, cancellationToken) : ValueTask.CompletedTask;
}

/// <summary>Adapter budżetu kosztów przekazujący rezerwacje i rozliczenia do <see cref="PostgresLlmBudget"/>.</summary>
public sealed class SportRentalBudgetAdapter(SportRentalZiarnoStoreHolder holder) : ILlmBudget
{
    public ValueTask<BudgetReservation> ReserveAsync(BudgetRequest request, CancellationToken cancellationToken) =>
        holder.ActiveBudget.ReserveAsync(request, cancellationToken);

    public ValueTask SettleAsync(BudgetReservation reservation, decimal actualCost, CancellationToken cancellationToken) =>
        holder.ActiveBudget.SettleAsync(reservation, actualCost, cancellationToken);
}

/// <summary>
/// Odbiorca audytu wywołań narzędzi <see cref="Toolbox"/> (<see cref="IToolAuditSink"/>) spięty z tabelą <c>AuditLogs</c>
/// aplikacji (<see cref="IAuditLogger"/>). Zapisuje rodzaj narzędzia (odczyt / zapis), czas wykonania, korelację
/// <see cref="AiOperationContext"/> oraz wynik strażnika wstrzyknięć — bez blokowania odpowiedzi modelu w razie błędu audytu.
/// </summary>
public sealed class SportRentalToolAuditSink(IServiceScopeFactory scopeFactory) : IToolAuditSink
{
    public async ValueTask RecordAsync(ToolAuditRecord record, CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(record.Tenant, out var tenantId) || tenantId == Guid.Empty)
        {
            return;
        }

        Guid? actorUserId = Guid.TryParse(record.User, out var parsedUser) && parsedUser != Guid.Empty
            ? parsedUser
            : null;

        var actionPrefix = record.InjectionDetected
            ? "AiTool.InjectionWarning"
            : !record.Success
                ? "AiTool.Error"
                : record.Writes
                    ? "AiTool.Write"
                    : "AiTool.Read";

        var opTag = record.AiOperation is { } op ? $" [op={op.Name}:{op.Id}]" : string.Empty;
        var summary = record.Success
            ? $"Narzędzie AI '{record.Tool}' wykonane ({record.Mode}, {record.Duration.TotalMilliseconds:0} ms){opTag}"
            : $"Narzędzie AI '{record.Tool}' nieudane ({record.Error ?? "błąd"}){opTag}";

        if (summary.Length > 950)
        {
            summary = summary[..950] + "…";
        }

        await using var scope = scopeFactory.CreateAsyncScope();
        var auditLogger = scope.ServiceProvider.GetRequiredService<IAuditLogger>();
        await auditLogger.LogTenantActionAsync(
            tenantId,
            $"{actionPrefix}.{record.Tool}",
            "AiTool",
            null,
            summary,
            actorUserId,
            actorName: null,
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>
/// Formatuje komunikaty dla użytkownika końcowego z typowanego <see cref="BudgetExceededDetails"/> (D269) —
/// bez ujawniania surowych identyfikatorów z <see cref="Exception.Message"/>.
/// </summary>
public static class ZiarnoBudgetMessages
{
    private static readonly CultureInfo Polish = CultureInfo.GetCultureInfo("pl-PL");

    public static string FormatPolishMessage(LlmException exception)
    {
        ArgumentNullException.ThrowIfNull(exception);

        if (exception.Budget is not { } details)
        {
            return "Wyczerpano budżet zapytań AI dla tej wypożyczalni. Spróbuj później lub poproś właściciela o zwiększenie limitu w Ustawieniach asystenta.";
        }

        var spent = details.Spent.ToString("0.00##", Polish);
        var limit = details.Limit.ToString("0.00##", Polish);
        var currency = string.IsNullOrWhiteSpace(details.Currency) ? "USD" : details.Currency;

        return details.Counter switch
        {
            BudgetCounter.TenantDaily =>
                $"Wyczerpano dzienny limit kosztów AI wypożyczalni ({spent} z {limit} {currency}; odnowienie o północy czasu polskiego). Właściciel może zmienić limit w Ustawieniach asystenta.",
            BudgetCounter.TenantMonthly =>
                $"Wyczerpano miesięczny limit kosztów AI wypożyczalni ({spent} z {limit} {currency}). Właściciel może zwiększyć budżet miesięczny w Ustawieniach asystenta.",
            BudgetCounter.UserDaily =>
                $"Wyczerpano Twój dzienny limit zapytań AI ({spent} z {limit} {currency}; odnowienie o północy czasu polskiego).",
            BudgetCounter.UserMonthly =>
                $"Wyczerpano Twój miesięczny limit zapytań AI ({spent} z {limit} {currency}).",
            _ =>
                $"Wyczerpano limit kosztów AI ({spent} z {limit} {currency})."
        };
    }
}
