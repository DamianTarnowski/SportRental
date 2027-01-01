using System.Globalization;
using Microsoft.AspNetCore.Components;
using Microsoft.EntityFrameworkCore;
using MudBlazor;
using SportRental.Admin.Services.Cache;
using SportRental.Admin.Services.Dashboard;
using SportRental.Admin.Services.Time;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;
using SportRental.Infrastructure.Tenancy;

namespace SportRental.Admin.Components.Pages;

public partial class Dashboard : IDisposable
{
    [Inject] private IDbContextFactory<ApplicationDbContext> DbFactory { get; set; } = default!;
    [Inject] private ITenantProvider TenantProvider { get; set; } = default!;
    [Inject] private DashboardMetricsService MetricsService { get; set; } = default!;
    [Inject] private ShopSetup Setup { get; set; } = default!;
    [Inject] private IAppCache AppCache { get; set; } = default!;
    [Inject] private TimeProvider Clock { get; set; } = default!;
    [Inject] private ILogger<Dashboard> Logger { get; set; } = default!;

    public sealed record DashboardInitialSnapshot(
        Guid TenantId, string TenantName, DateTime AsOfLocal, DashboardMetrics Metrics,
        List<TimelineEvent> Timeline, DashboardActivity Activity, SetupList? Setup);

    [PersistentState(AllowUpdates = false)]
    public DashboardInitialSnapshot? InitialState { get; set; }

    private static readonly CultureInfo Polish = CultureInfo.GetCultureInfo("pl-PL");
    private readonly CancellationTokenSource _lifetime = new();
    private DashboardInitialSnapshot? _data;
    private bool _refreshing;
    private string? _error;

    protected override Task OnInitializedAsync()
    {
        if (InitialState is { } snapshot && snapshot.TenantId == TenantProvider.GetCurrentTenantId())
        {
            _data = snapshot;
            InitialState = null;
            return Task.CompletedTask;
        }

        return RefreshAsync();
    }

    private async Task RefreshAsync()
    {
        if (_refreshing || _lifetime.IsCancellationRequested)
            return;

        if (TenantProvider.GetCurrentTenantId() is not Guid tenantId || tenantId == Guid.Empty)
        {
            _error = "Wybierz wypożyczalnię, aby wyświetlić pulpit.";
            return;
        }

        _refreshing = true;
        _error = null;
        var ct = _lifetime.Token;
        try
        {
            // One clock sample for all sections, including the Polish midnight boundary.
            var nowUtc = Clock.GetUtcNow().UtcDateTime;
            var tenant = AppCache.GetTenantNameAsync(tenantId, ct);
            var metrics = MetricsService.GetAtAsync(tenantId, nowUtc, ct);
            var timeline = MetricsService.GetTimelineAtAsync(tenantId, nowUtc, ct);
            var activity = ReadActivityAsync(tenantId, nowUtc, ct);
            var setup = ReadSetupAsync(tenantId, ct);
            await Task.WhenAll(tenant, metrics, timeline, activity, setup);
            ct.ThrowIfCancellationRequested();

            _data = new DashboardInitialSnapshot(tenantId,
                string.IsNullOrWhiteSpace(tenant.Result) ? "RentSpot" : tenant.Result,
                PolishTimeZone.FromUtc(nowUtc), metrics.Result, timeline.Result, activity.Result, setup.Result);
            if (!RendererInfo.IsInteractive)
                InitialState = _data;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The operator navigated away before the dashboard was ready.
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Unable to load dashboard for tenant {TenantId}", tenantId);
            _error = _data is null
                ? "Nie udało się wczytać pulpitu. Spróbuj ponownie."
                : "Nie udało się odświeżyć pulpitu. Nadal widzisz ostatnio pobrane dane.";
        }
        finally
        {
            _refreshing = false;
        }
    }

    /// <summary>Pulpit ma działać także bez podpowiedzi „Pierwsze kroki”.</summary>
    private async Task<SetupList?> ReadSetupAsync(Guid tenantId, CancellationToken ct)
    {
        try
        {
            return await Setup.ReadAsync(tenantId, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger.LogWarning(ex, "Unable to load setup steps for tenant {TenantId}", tenantId);
            return null;
        }
    }

    private async Task<DashboardActivity> ReadActivityAsync(Guid tenantId, DateTime nowUtc, CancellationToken ct)
    {
        await using var db = await DbFactory.CreateTenantDbContextAsync(tenantId, ct);
        return await DashboardActivity.ReadAsync(db, nowUtc, ct);
    }

    private static string TimePosition(DateTime local) =>
        (local.TimeOfDay.TotalMinutes / 14.4).ToString("0.##", CultureInfo.InvariantCulture);

    private static string EventStyle(TimelineEvent evt, DateTime local) => evt.Type switch
    {
        TimelineEventType.Pickup => "pickup",
        TimelineEventType.Return when evt.LocalTime >= local => "return",
        _ => "late"
    };

    private static string TrustTitle(CustomerTrustLevel trust) => trust switch
    {
        CustomerTrustLevel.Good => "Zweryfikowany",
        CustomerTrustLevel.Watch => "Wymaga uwagi",
        CustomerTrustLevel.Restricted => "Ograniczenia",
        _ => "Niezweryfikowany"
    };

    private static string TrustIcon(CustomerTrustLevel trust) => trust switch
    {
        CustomerTrustLevel.Good => Icons.Material.Filled.VerifiedUser,
        CustomerTrustLevel.Watch => Icons.Material.Filled.ErrorOutline,
        CustomerTrustLevel.Restricted => Icons.Material.Filled.Block,
        _ => Icons.Material.Filled.PersonOutline
    };

    public void Dispose()
    {
        _lifetime.Cancel();
        _lifetime.Dispose();
    }
}
