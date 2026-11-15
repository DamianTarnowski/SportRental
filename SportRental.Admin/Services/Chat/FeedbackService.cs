using Microsoft.EntityFrameworkCore;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;

namespace SportRental.Admin.Services.Chat;

/// <summary>
/// Zapis i odczyt zgłoszeń użytkowników. Tworzony przez floating chat tool calls
/// (report_bug, submit_feedback) albo bezpośrednio przez UI „Zgłoś błąd".
/// </summary>
public sealed class FeedbackService
{
    private readonly IDbContextFactory<ApplicationDbContext> _dbFactory;
    private readonly ILogger<FeedbackService> _logger;

    public FeedbackService(IDbContextFactory<ApplicationDbContext> dbFactory, ILogger<FeedbackService> logger)
    {
        _dbFactory = dbFactory;
        _logger = logger;
    }

    public async Task<Guid> SaveAsync(UserFeedback feedback, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        db.EnableSystemCrossTenantAccess();
        if (feedback.Id == Guid.Empty) feedback.Id = Guid.NewGuid();
        if (feedback.CreatedAtUtc == default) feedback.CreatedAtUtc = DateTime.UtcNow;
        if (feedback.Message.Length > 8000) feedback.Message = feedback.Message[..8000];
        if (feedback.CurrentPage is { Length: > 512 }) feedback.CurrentPage = feedback.CurrentPage[..512];
        if (string.IsNullOrWhiteSpace(feedback.ContextJson))
        {
            feedback.ContextJson = null;
        }
        else
        {
            try
            {
                using var _ = System.Text.Json.JsonDocument.Parse(feedback.ContextJson);
            }
            catch (System.Text.Json.JsonException)
            {
                feedback.ContextJson = System.Text.Json.JsonSerializer.Serialize(new { raw = feedback.ContextJson.Length > 4000 ? feedback.ContextJson[..4000] : feedback.ContextJson });
            }
        }
        db.UserFeedbacks.Add(feedback);
        await db.SaveChangesAsync(ct);
        _logger.LogInformation(
            "UserFeedback saved Id={Id} Tenant={Tenant} Type={Type} Page={Page}",
            feedback.Id, feedback.TenantId, feedback.Type, feedback.CurrentPage);
        return feedback.Id;
    }

    /// <summary>
    /// Lista zgłoszeń. Fail-closed dla ról niebędących SuperAdminem: brak <paramref name="callerTenantId"/>
    /// rzuca <see cref="UnauthorizedAccessException"/>.
    /// </summary>
    public async Task<List<UserFeedback>> ListAsync(
        Guid? callerTenantId,
        bool isSuperAdmin,
        FeedbackType? type = null,
        bool? isResolved = null,
        int limit = 200,
        CancellationToken ct = default)
    {
        if (!isSuperAdmin && (!callerTenantId.HasValue || callerTenantId.Value == Guid.Empty))
        {
            throw new UnauthorizedAccessException("Brak kontekstu wypożyczalni do odczytu zgłoszeń.");
        }

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        db.EnableSystemCrossTenantAccess();
        var query = db.UserFeedbacks.IgnoreQueryFilters().AsNoTracking();

        if (!isSuperAdmin)
        {
            query = query.Where(uf => uf.TenantId == callerTenantId!.Value);
        }
        else if (callerTenantId.HasValue && callerTenantId.Value != Guid.Empty)
        {
            query = query.Where(uf => uf.TenantId == callerTenantId.Value);
        }

        if (type.HasValue)
            query = query.Where(uf => uf.Type == type.Value);

        if (isResolved.HasValue)
            query = query.Where(uf => uf.IsResolved == isResolved.Value);

        return await query
            .OrderByDescending(uf => uf.CreatedAtUtc)
            .Take(Math.Clamp(limit, 1, 1000))
            .ToListAsync(ct);
    }

    public async Task ResolveAsync(
        Guid feedbackId,
        Guid? callerTenantId,
        bool isSuperAdmin,
        string resolvedBy,
        string? notes = null,
        CancellationToken ct = default)
    {
        if (!isSuperAdmin && (!callerTenantId.HasValue || callerTenantId.Value == Guid.Empty))
        {
            throw new UnauthorizedAccessException("Brak kontekstu wypożyczalni do zamknięcia zgłoszenia.");
        }

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        db.EnableSystemCrossTenantAccess();
        var fb = await db.UserFeedbacks.IgnoreQueryFilters()
            .FirstOrDefaultAsync(uf => uf.Id == feedbackId, ct);
        if (fb is null) return;

        if (!isSuperAdmin && fb.TenantId != callerTenantId!.Value)
        {
            throw new UnauthorizedAccessException("Brak uprawnień do modyfikacji zgłoszenia innej wypożyczalni.");
        }

        fb.IsResolved = true;
        fb.ResolvedAtUtc = DateTime.UtcNow;
        fb.ResolvedBy = resolvedBy;
        fb.ResolutionNotes = notes;
        await db.SaveChangesAsync(ct);
    }
}
