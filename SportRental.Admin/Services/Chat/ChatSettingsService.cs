using Microsoft.EntityFrameworkCore;
using SportRental.Admin.Services.Ai;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;

namespace SportRental.Admin.Services.Chat;

public sealed record TenantAiGovernanceDto(
    Guid TenantId,
    AiWriteMode AiWriteMode,
    decimal? DailyBudgetUsd,
    decimal? MonthlyBudgetUsd,
    decimal EffectiveDailyBudgetUsd,
    decimal EffectiveMonthlyBudgetUsd);

/// <summary>
/// Get/Update globalnych ustawień chat (domyślny model + czy user może wybierać)
/// oraz odczyt/zapis trybu AI write-actions i budżetów dziennych/miesięcznych per tenant
/// z natychmiastową inwalidacją bufora <see cref="SportRentalZiarnoStoreHolder.InvalidateTenantLimits"/>.
/// </summary>
public sealed class ChatSettingsService
{
    private readonly IDbContextFactory<ApplicationDbContext> _dbFactory;
    private readonly ILogger<ChatSettingsService> _logger;
    private readonly SportRentalZiarnoStoreHolder? _ziarnoStore;

    public ChatSettingsService(
        IDbContextFactory<ApplicationDbContext> dbFactory,
        ILogger<ChatSettingsService> logger,
        SportRentalZiarnoStoreHolder? ziarnoStore = null)
    {
        _dbFactory = dbFactory;
        _logger = logger;
        _ziarnoStore = ziarnoStore;
    }

    public async Task<ChatSettings> GetAsync(CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var s = await db.ChatSettings.FirstOrDefaultAsync(x => x.Id == Guid.Empty, ct);
        if (s != null)
        {
            var normalized = OpenAiChatService.NormalizeModelName(s.DefaultModel);
            if (!string.Equals(s.DefaultModel, normalized, StringComparison.Ordinal))
            {
                s.DefaultModel = normalized;
                s.UpdatedAtUtc = DateTime.UtcNow;
                try { await db.SaveChangesAsync(ct); } catch { /* ignore concurrent update */ }
            }
            return s;
        }

        s = new ChatSettings
        {
            Id = Guid.Empty,
            DefaultModel = OpenAiChatService.PrimaryModel,
            AllowUserModelChoice = true,
            UpdatedAtUtc = DateTime.UtcNow
        };
        db.ChatSettings.Add(s);
        try { await db.SaveChangesAsync(ct); } catch { /* race-conditions tolerujemy */ }
        return s;
    }

    public async Task UpdateAsync(string defaultModel, bool allowUserChoice, string? updatedBy, CancellationToken ct = default)
    {
        if (!OpenAiChatService.AllowedDeployments.Contains(defaultModel))
            throw new ArgumentException($"Niedozwolony model: {defaultModel}");

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var s = await db.ChatSettings.FirstOrDefaultAsync(x => x.Id == Guid.Empty, ct);
        if (s == null)
        {
            s = new ChatSettings { Id = Guid.Empty };
            db.ChatSettings.Add(s);
        }
        s.DefaultModel = defaultModel;
        s.AllowUserModelChoice = allowUserChoice;
        s.UpdatedAtUtc = DateTime.UtcNow;
        s.UpdatedBy = updatedBy;
        await db.SaveChangesAsync(ct);
        _logger.LogInformation("ChatSettings updated by {User}: model={Model} allowChoice={Allow}", updatedBy, defaultModel, allowUserChoice);
    }

    public async Task<AiWriteMode> GetTenantWriteModeAsync(Guid tenantId, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateTenantDbContextAsync(tenantId, ct);
        var mode = await db.Tenants
            .AsNoTracking()
            .Where(t => t.Id == tenantId)
            .Select(t => (AiWriteMode?)t.AiWriteMode)
            .FirstOrDefaultAsync(ct);
        return mode ?? AiWriteMode.Suggest;
    }

    public async Task UpdateTenantWriteModeAsync(Guid tenantId, AiWriteMode mode, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateTenantDbContextAsync(tenantId, ct);
        var tenant = await db.Tenants.FirstOrDefaultAsync(t => t.Id == tenantId, ct)
            ?? throw new InvalidOperationException("Nie znaleziono wypożyczalni.");
        tenant.AiWriteMode = mode;
        await db.SaveChangesAsync(ct);
    }

    public async Task<TenantAiGovernanceDto> GetTenantAiGovernanceAsync(Guid tenantId, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateTenantDbContextAsync(tenantId, ct);
        var row = await db.Tenants
            .AsNoTracking()
            .Where(t => t.Id == tenantId)
            .Select(t => new { t.AiWriteMode, t.AiDailyBudgetUsd, t.AiMonthlyBudgetUsd })
            .FirstOrDefaultAsync(ct);

        var defaultDaily = _ziarnoStore?.DefaultLimits.TenantDaily ?? SportRentalZiarnoStoreHolder.DefaultTenantDailyUsd;
        var defaultMonthly = _ziarnoStore?.DefaultLimits.TenantMonthly ?? SportRentalZiarnoStoreHolder.DefaultTenantMonthlyUsd;

        return new TenantAiGovernanceDto(
            TenantId: tenantId,
            AiWriteMode: row?.AiWriteMode ?? AiWriteMode.Suggest,
            DailyBudgetUsd: row?.AiDailyBudgetUsd,
            MonthlyBudgetUsd: row?.AiMonthlyBudgetUsd,
            EffectiveDailyBudgetUsd: row?.AiDailyBudgetUsd ?? defaultDaily,
            EffectiveMonthlyBudgetUsd: row?.AiMonthlyBudgetUsd ?? defaultMonthly);
    }

    public async Task<TenantAiGovernanceDto> UpdateTenantAiGovernanceAsync(
        Guid tenantId,
        AiWriteMode mode,
        decimal? dailyBudgetUsd,
        decimal? monthlyBudgetUsd,
        CancellationToken ct = default)
    {
        if (dailyBudgetUsd is < 0m or > 10_000m)
            throw new ArgumentOutOfRangeException(nameof(dailyBudgetUsd), "Dzienny budżet AI musi mieścić się w przedziale 0 – 10 000 USD.");
        if (monthlyBudgetUsd is < 0m or > 100_000m)
            throw new ArgumentOutOfRangeException(nameof(monthlyBudgetUsd), "Miesięczny budżet AI musi mieścić się w przedziale 0 – 100 000 USD.");
        if (dailyBudgetUsd.HasValue && monthlyBudgetUsd.HasValue && monthlyBudgetUsd.Value < dailyBudgetUsd.Value)
            throw new ArgumentException("Miesięczny budżet AI nie może być niższy od budżetu dziennego.");

        await using var db = await _dbFactory.CreateTenantDbContextAsync(tenantId, ct);
        var tenant = await db.Tenants.FirstOrDefaultAsync(t => t.Id == tenantId, ct)
            ?? throw new InvalidOperationException("Nie znaleziono wypożyczalni.");

        tenant.AiWriteMode = mode;
        tenant.AiDailyBudgetUsd = dailyBudgetUsd.HasValue ? decimal.Round(dailyBudgetUsd.Value, 4) : null;
        tenant.AiMonthlyBudgetUsd = monthlyBudgetUsd.HasValue ? decimal.Round(monthlyBudgetUsd.Value, 4) : null;
        await db.SaveChangesAsync(ct);

        _ziarnoStore?.InvalidateTenantLimits(tenantId);
        return await GetTenantAiGovernanceAsync(tenantId, ct);
    }
}
