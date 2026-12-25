using System.Globalization;
using Microsoft.EntityFrameworkCore;
using SportRental.Admin.Services.Ai;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;

namespace SportRental.Admin.Services.Chat;

internal sealed record TenantAiPreferences(AiWriteMode Mode, decimal? Daily, decimal? Monthly)
{
    internal static TenantAiPreferences From(TenantAiGovernanceDto saved) =>
        new(saved.AiWriteMode, saved.DailyBudgetUsd, saved.MonthlyBudgetUsd);

    internal string? Error => this switch
    {
        { Mode: not (AiWriteMode.Suggest or AiWriteMode.AutoExecute) } => "Wybierz sposób zapisu zmian.",
        { Daily: < 0m or > 10_000m } => "Limit dzienny musi wynosić od 0 do 10 000 USD.",
        { Monthly: < 0m or > 100_000m } => "Limit miesięczny musi wynosić od 0 do 100 000 USD.",
        _ when Daily is decimal day && day != decimal.Round(day, 4) ||
               Monthly is decimal month && month != decimal.Round(month, 4)
            => "Podaj kwotę z dokładnością do czterech miejsc po przecinku.",
        _ when Daily > Monthly => "Limit miesięczny nie może być niższy od dziennego.",
        _ => null
    };

    internal string Describe() =>
        $"{Mode}, dzień {Budget(Daily)}, miesiąc {Budget(Monthly)}";

    private static string Budget(decimal? amount) =>
        amount is decimal value ? value.ToString("0.00##", CultureInfo.InvariantCulture) + " USD" : "limit platformy";
}

internal closed record class TenantPolicyEdit
{
    internal sealed record SetMode(AiWriteMode Mode) : TenantPolicyEdit;
    internal sealed record SetLimits(AiWriteMode? Mode, decimal? Daily, decimal? Monthly) : TenantPolicyEdit;
    internal sealed record Restore(TenantAiPreferences Previous) : TenantPolicyEdit;
}

internal sealed record PolicyInvalid(string Message);
internal sealed record PolicyConflict(TenantAiGovernanceDto Current);
internal union PolicyUpdate(TenantAiGovernanceDto, PolicyInvalid, PolicyConflict);

public sealed partial class ChatSettingsService
{
    public async Task<TenantAiGovernanceDto> GetTenantAiGovernanceAsync(Guid tenantId, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateTenantDbContextAsync(tenantId, ct);
        var stored = await db.Tenants.AsNoTracking().Where(t => t.Id == tenantId)
            .Select(t => new TenantAiPreferences(t.AiWriteMode, t.AiDailyBudgetUsd, t.AiMonthlyBudgetUsd))
            .SingleOrDefaultAsync(ct);
        return Describe(tenantId, stored ?? new TenantAiPreferences(AiWriteMode.Suggest, null, null));
    }

    /// <summary>
    /// Absent limits inherit the actual platform defaults. An explicitly
    /// unlimited platform budget stays null, distinct from a zero allowance.
    /// </summary>
    internal TenantAiGovernanceDto Describe(Guid tenantId, TenantAiPreferences policy)
    {
        var daily = _ziarnoStore is null ? SportRentalZiarnoStoreHolder.DefaultTenantDailyUsd : _ziarnoStore.DefaultLimits.TenantDaily;
        var monthly = _ziarnoStore is null ? SportRentalZiarnoStoreHolder.DefaultTenantMonthlyUsd : _ziarnoStore.DefaultLimits.TenantMonthly;
        return new TenantAiGovernanceDto(tenantId, policy.Mode, policy.Daily, policy.Monthly,
            policy.Daily ?? daily, policy.Monthly ?? monthly);
    }

    /// <summary>
    /// The form submits the values originally displayed. A concurrent change
    /// must never silently select automatic writes or restore a previous limit.
    /// </summary>
    internal async Task<PolicyUpdate> SavePolicyAsync(
        Guid tenantId, TenantPolicyEdit edit, Guid? actor, string? user,
        TenantAiGovernanceDto? expected = null, CancellationToken ct = default)
    {
        if (tenantId == Guid.Empty || expected is not null && expected.TenantId != tenantId)
            return new PolicyInvalid("Wybierz wypożyczalnię, aby zmienić ustawienia.");
        if (edit is TenantPolicyEdit.Restore && expected is null)
            return new PolicyInvalid("Wczytaj aktualne ustawienia przed cofnięciem zapisu.");

        var result = await PostgresSerializationRetry.ExecuteConditionalAsync<PolicyUpdate>(
            _dbFactory, async (db, postgres, token) =>
            {
                var tenant = postgres
                    ? await db.Tenants.FromSqlInterpolated(
                            $"SELECT * FROM \"Tenants\" WHERE \"Id\" = {tenantId} FOR UPDATE")
                        .SingleOrDefaultAsync(token)
                    : await db.Tenants.SingleOrDefaultAsync(t => t.Id == tenantId, token);
                if (tenant is null)
                    return (new PolicyInvalid("Nie znaleziono wypożyczalni."), false);

                var before = new TenantAiPreferences(tenant.AiWriteMode, tenant.AiDailyBudgetUsd, tenant.AiMonthlyBudgetUsd);
                var current = Describe(tenantId, before);
                if (expected is not null && current != expected)
                    return (new PolicyConflict(current), false);

                var next = edit switch
                {
                    TenantPolicyEdit.SetMode mode => before with { Mode = mode.Mode },
                    TenantPolicyEdit.SetLimits limits => new TenantAiPreferences(
                        limits.Mode ?? before.Mode, limits.Daily, limits.Monthly),
                    TenantPolicyEdit.Restore undo => undo.Previous
                };
                if (next.Error is { } problem)
                    return (new PolicyInvalid(problem), false);
                if (before == next)
                    return (current, false);

                tenant.AiWriteMode = next.Mode;
                tenant.AiDailyBudgetUsd = next.Daily;
                tenant.AiMonthlyBudgetUsd = next.Monthly;
                db.AuditLogs.Add(new AuditLog
                {
                    Id = Guid.NewGuid(), Date = DateTime.UtcNow, TenantId = tenantId, EntityType = nameof(Tenant),
                    EntityId = tenantId, UserGuid = actor, UserId = user,
                    Action = edit switch
                    {
                        TenantPolicyEdit.SetMode => "AiWriteMode.Updated",
                        TenantPolicyEdit.SetLimits => "AiGovernance.Updated",
                        TenantPolicyEdit.Restore => "AiGovernance.Restored"
                    },
                    Message = $"Ustawienia asystenta. Poprzednio {before.Describe()}. Po zapisie {next.Describe()}."
                });
                await db.SaveChangesAsync(token);
                return (Describe(tenantId, next), true);
            }, tenantId, cancellationToken: ct);

        if (result is TenantAiGovernanceDto)
            _ziarnoStore?.InvalidateTenantLimits(tenantId);
        return result;
    }

}
