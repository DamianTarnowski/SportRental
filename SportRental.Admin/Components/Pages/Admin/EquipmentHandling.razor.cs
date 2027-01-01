using Microsoft.AspNetCore.Components;
using Microsoft.EntityFrameworkCore;
using SportRental.Infrastructure.Data;
using SportRental.Admin.Services.Rentals;
using SportRental.Shared.Services;
using SportRental.Infrastructure.Domain;

namespace SportRental.Admin.Components.Pages.Admin;

public partial class EquipmentHandling : IDisposable
{
    [Inject] private TimeProvider Clock { get; set; } = default!;

    private readonly LatestRead _load = new();
    private readonly HashSet<Guid> _expandedRows = [];
    private (Guid? Product, Guid? Rental, EquipmentQueue Queue)? _lastContext;
    private string? _route;
    private EquipmentQueue _queue = new EquipmentQueue.Issues();
    private EquipmentPage? _page;
    private string? _search;
    private string? _loadError;
    private bool _disposed;

    private int _toIssueCount => _page?.ReadyToIssue ?? 0;
    private int _toReturnCount => _page?.ToReturn ?? 0;
    private DateTime MeasuredAtUtc => _page?.MeasuredAtUtc ?? Clock.GetUtcNow().UtcDateTime;
    private List<Rental>? Rows => !_load.IsBusy && _page is { } page && page.Queue == _queue ? page.Rows : null;
    private List<Rental>? _toIssueRentals => _queue is EquipmentQueue.Issues ? Rows : null;
    private List<Rental>? _toReturnRentals => _queue is EquipmentQueue.Returns ? Rows : null;
    private List<Rental>? _historyRentals => _queue is EquipmentQueue.History ? Rows : null;
    private bool HasContextFilter => ProductId.HasValue || RentalId.HasValue;
    private string ActiveFilterLabel => string.Join(" · ", new[]
    {
        ProductId is { } product ? _page?.ProductName ?? $"Produkt #{ShortId(product)}" : null,
        RentalId is { } rental ? $"Wynajem #{ShortId(rental)}" : null
    }.Where(part => part is not null));

    private static string ShortId(Guid id) => id.ToString("N")[..8].ToUpperInvariant();

    protected override Task OnParametersSetAsync()
    {
        if (_disposed) return Task.CompletedTask;
        // Enhanced navigation can supply the destination's query string to
        // this component just before disposal. Do not fetch a fresh issues
        // queue while switching from equipment history to a rental.
        var path = Navigation.ToAbsoluteUri(Navigation.Uri).AbsolutePath.TrimEnd('/');
        _route ??= path;
        if (!string.Equals(path, _route, StringComparison.OrdinalIgnoreCase))
        {
            _load.Cancel();
            _lastContext = null;
            return Task.CompletedTask;
        }

        var requested = EquipmentQueue.FromAction(Action);
        if (_lastContext == (ProductId, RentalId, requested))
            return Task.CompletedTask;
        if (_lastContext?.Product != ProductId || _lastContext?.Rental != RentalId)
            _search = null;
        _lastContext = (ProductId, RentalId, requested);
        _queue = requested;
        _page = null;
        return ReadPageAsync(1);
    }

    private void SwitchQueue(int index)
    {
        if (_disposed || index is < 0 or > 2 || index == _queue.Index)
            return;

        // Only the route handler publishes a tab and starts its query. This also
        // covers scanner links, navigation history and a delayed browser round trip.
        var target = EquipmentQueue.FromIndex(index);
        Navigation.NavigateTo(Navigation.GetUriWithQueryParameter("action", target.Action), replace: true);
    }

    private void ClearContextFilter() =>
        Navigation.NavigateTo($"/admin/equipment-handling?action={_queue.Action}", replace: true);

    private Task ChangeSearchAsync(string? value)
    {
        _search = value;
        return ReadPageAsync(1, debounce: !string.IsNullOrWhiteSpace(value));
    }

    private void ToggleHistoryRow(Guid id)
    {
        if (!_expandedRows.Add(id))
            _expandedRows.Remove(id);
    }

    private async Task RefreshAsync()
    {
        if (_disposed) return;
        await LoadData();
        if (!_disposed) await InvokeAsync(StateHasChanged);
    }

    private Task LoadData() => ReadPageAsync(_page?.Number ?? 1);
    private Task ChangePageAsync(int number) => ReadPageAsync(number);

    private Task ReadPageAsync(int number, bool debounce = false)
    {
        _expandedRows.Clear();
        _loadError = null;
        var query = new EquipmentQuery(_queue, RentalId, ProductId, _search);
        return _load.RunAsync<EquipmentPage?>(async ct =>
        {
            await using var db = await DbFactory.CreateDbContextAsync(ct);
            var shopId = await ResolveShopAsync(db, ct);
            ct.ThrowIfCancellationRequested();
            if (shopId == Guid.Empty)
                return null;

            db.RequireTenant(shopId);
            return await query.ReadAsync(db, shopId, number, Clock.GetUtcNow().UtcDateTime, ct);
        }, result =>
        {
            _page = result;
            if (result is null)
                _loadError = "Brak aktywnej wypożyczalni.";
        }, ex =>
        {
            Logger.LogError(ex, "Unable to load equipment queue {Queue}", query.Queue.Action);
            _page = null;
            _loadError = "Nie udało się odczytać wydań i zwrotów.";
        }, debounce);
    }

    private async Task<Guid> ResolveShopAsync(ApplicationDbContext db, CancellationToken ct)
    {
        if (TenantProvider.GetCurrentTenantId() is Guid tenant && tenant != Guid.Empty)
            return tenant;
#pragma warning disable BL0013
        var authState = AuthStateTask is not null
            ? await AuthStateTask
            : await AuthStateProvider.GetAuthenticationStateAsync();
#pragma warning restore BL0013
        if (Guid.TryParse(authState.User.FindFirst("tenant-id")?.Value, out var fromClaim) && fromClaim != Guid.Empty)
            return fromClaim;
        if (!Guid.TryParse(UserManager.GetUserId(authState.User), out var userId))
            return Guid.Empty;
        return await db.Users.AsNoTracking().Where(u => u.Id == userId)
            .Select(u => u.TenantId).SingleOrDefaultAsync(ct) ?? Guid.Empty;
    }

    public void Dispose()
    {
        _disposed = true;
        _load.Dispose();
    }
}
