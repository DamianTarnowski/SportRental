using Microsoft.EntityFrameworkCore;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;

namespace SportRental.Admin.Services.Chat;

/// <summary>
/// Get/Update globalnych ustawień chat (domyślny model + czy user może wybierać)
/// oraz odczyt/zapis trybu AI write-actions per tenant.
/// </summary>
public sealed class ChatSettingsService
{
    private readonly IDbContextFactory<ApplicationDbContext> _dbFactory;
    private readonly ILogger<ChatSettingsService> _logger;

    public ChatSettingsService(IDbContextFactory<ApplicationDbContext> dbFactory, ILogger<ChatSettingsService> logger)
    {
        _dbFactory = dbFactory;
        _logger = logger;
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
}
