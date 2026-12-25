using System.Globalization;
using Microsoft.AspNetCore.Components;
using MudBlazor;
using SportRental.Admin.Services.Chat;
using SportRental.Infrastructure.Domain;

namespace SportRental.Admin.Components.Pages.Admin;

public partial class AiChatSettings
{
    [Inject] private ILogger<AiChatSettings> Logger { get; set; } = default!;

    private static readonly CultureInfo Polish = CultureInfo.GetCultureInfo("pl-PL");
    private TenantAiGovernanceDto? _savedPolicy;
    private TenantAiGovernanceDto? _newerPolicy;
    private TenantAiPreferences? _previousPolicy;
    private AiWriteMode _mode;
    private string _dailyInput = "";
    private string _monthlyInput = "";
    private string? _loadError;
    private string? _saveError;

    private TenantAiPreferences? Draft =>
        TryLimit(_dailyInput, out var daily) && TryLimit(_monthlyInput, out var monthly)
            ? new TenantAiPreferences(_mode, daily, monthly)
            : null;

    private string? PolicyProblem => Draft is { } draft
        ? draft.Error
        : "Podaj kwoty w USD z dokładnością do czterech miejsc po przecinku lub zostaw puste pola.";

    private bool HasEdits => _savedPolicy is { } saved && TenantAiPreferences.From(saved) != Draft;
    private bool CanSave => HasEdits && _newerPolicy is null && !_isSavingTenant && PolicyProblem is null;

    private bool MonthlyLimitAppliesFirst
    {
        get
        {
            if (Draft is not { Error: null } draft)
                return false;
            var effective = SettingsService.Describe(_tenantId, draft);
            return effective.EffectiveDailyBudgetUsd > effective.EffectiveMonthlyBudgetUsd;
        }
    }

    internal static bool TryLimit(string text, out decimal? amount)
    {
        amount = null;
        if (string.IsNullOrWhiteSpace(text))
            return true;
        var normalized = text.Trim().Replace(',', '.');
        var point = normalized.IndexOf('.');
        if (point >= 0 && normalized.Length - point - 1 > 4)
            return false;
        if (!decimal.TryParse(normalized, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value))
            return false;
        amount = value;
        return true;
    }

    private void UseSaved(TenantAiGovernanceDto settings)
    {
        _savedPolicy = settings;
        _newerPolicy = null;
        _mode = settings.AiWriteMode;
        _dailyInput = FormatInput(settings.DailyBudgetUsd);
        _monthlyInput = FormatInput(settings.MonthlyBudgetUsd);
        _saveError = null;
    }

    private void ReadLatest(TenantAiGovernanceDto latest)
    {
        _previousPolicy = null;
        UseSaved(latest);
    }

    private async Task RefreshPolicyAsync()
    {
        if (_isSavingTenant || _tenantId == Guid.Empty)
            return;
        _isSavingTenant = true;
        try
        {
            ReadLatest(await SettingsService.GetTenantAiGovernanceAsync(_tenantId));
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Unable to reload assistant settings for {TenantId}", _tenantId);
            _saveError = "Nie udało się wczytać obecnych ustawień. Spróbuj ponownie.";
        }
        finally
        {
            _isSavingTenant = false;
        }
    }

    private Task SaveTenantGovernanceAsync() => CanSave && Draft is { } draft
        ? ApplyPolicyAsync(new TenantPolicyEdit.SetLimits(draft.Mode, draft.Daily, draft.Monthly))
        : Task.CompletedTask;

    private Task RestorePreviousAsync() =>
        _previousPolicy is { } previous && !HasEdits && _newerPolicy is null
            ? ApplyPolicyAsync(new TenantPolicyEdit.Restore(previous))
            : Task.CompletedTask;

    private async Task ApplyPolicyAsync(TenantPolicyEdit edit)
    {
        if (_isSavingTenant || _isLoading || _tenantId == Guid.Empty || _savedPolicy is not { } expected)
            return;
        _isSavingTenant = true;
        _saveError = null;
        try
        {
            var outcome = await SettingsService.SavePolicyAsync(_tenantId, edit, _actorUserId, _actorEmail, expected);
            switch (outcome)
            {
                case TenantAiGovernanceDto saved:
                    var restored = edit is TenantPolicyEdit.Restore;
                    _previousPolicy = restored ? null : TenantAiPreferences.From(expected);
                    UseSaved(saved);
                    Snackbar.Add(restored ? "Przywrócono poprzednie ustawienia." : "Zapisano ustawienia asystenta.", Severity.Success);
                    break;
                case PolicyInvalid invalid:
                    _saveError = invalid.Message;
                    break;
                case PolicyConflict changed:
                    _newerPolicy = changed.Current;
                    break;
            }
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Unable to update assistant settings for {TenantId}", _tenantId);
            _saveError = "Nie udało się potwierdzić zapisu. Sprawdź aktualne ustawienia przed kolejną zmianą.";
        }
        finally
        {
            _isSavingTenant = false;
        }
    }

    private static string FormatInput(decimal? amount) => amount?.ToString("0.00##", Polish) ?? "";
    private static string Money(decimal amount) => amount.ToString("#,##0.00##", Polish) + " USD";
    private static string LimitText(decimal? amount) => amount.HasValue ? Money(amount.Value) : "Bez limitu";
    private static string Percentage(decimal spent, decimal limit) =>
        (limit <= 0m ? 0m : Math.Clamp(spent / limit * 100m, 0m, 100m)).ToString("0.##", CultureInfo.InvariantCulture);
}
