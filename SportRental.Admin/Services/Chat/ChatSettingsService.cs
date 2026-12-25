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
    decimal? EffectiveDailyBudgetUsd,
    decimal? EffectiveMonthlyBudgetUsd);

/// <summary>
/// Get/Update globalnych ustawień chat (domyślny model + czy user może wybierać)
/// oraz odczyt/zapis trybu AI write-actions i budżetów dziennych/miesięcznych per tenant
/// z natychmiastową inwalidacją bufora <see cref="SportRentalZiarnoStoreHolder.InvalidateTenantLimits"/>.
/// </summary>
public sealed partial class ChatSettingsService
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
}
