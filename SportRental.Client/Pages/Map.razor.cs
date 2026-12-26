using System.Globalization;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using SportRental.Shared.Formatting;
using SportRental.Shared.Models;
using SportRental.Shared.Time;

namespace SportRental.Client.Pages;

public partial class Map
{
    private static readonly CultureInfo Polish = CultureInfo.GetCultureInfo("pl-PL");
    private static readonly StringComparer ShopNames = StringComparer.Create(Polish, ignoreCase: true);
    private static readonly int[] Radii = [5, 10, 25, 50, 100];

    public sealed record MapSnapshot(string Path, CatalogMapResponse Catalog);

    [PersistentState(AllowUpdates = false)]
    public MapSnapshot? InitialState { get; set; }

    private ProductFilterRequest _filters = new();
    private CatalogMapResponse _catalog = new();
    private string? _path;
    private string? _periodError;
    private string? _loadError;
    private string _search = string.Empty;
    private CancellationTokenSource? _loading;
    private bool _disposed;
    private bool Busy => _loading is not null || DeferCatalogRead;
    private bool HasSelection => _filters.Category is not null || _filters.Search is not null ||
        _filters.TenantId.HasValue || _filters.City is not null || _filters.Voivodeship is not null ||
        _filters.MinPrice.HasValue || _filters.MaxPrice.HasValue || _filters.Available == true;

    private string OfferPath(CatalogShopDto shop) =>
        (_filters with { TenantId = shop.TenantId, Page = 1 }).ToCatalogPath();

    protected override async Task OnParametersSetAsync()
    {
        if (_disposed) return;
        if (LeavingCatalogRoute(Navigation, "map"))
        {
            var previous = _loading;
            _loading = null;
            _path = null;
            previous?.Cancel();
            return;
        }
        var next = ReadCatalogFilters(out var error);
        var path = next.ToMapPath();
        if (await SupersededNavigationAsync(Navigation, JS) || (path == _path && _periodError == error))
            return;
        _path = path;
        _filters = next;
        _search = next.Search ?? string.Empty;
        _periodError = error;
        if (!DeferCatalogRead) await ReloadAsync();
    }

    private Task ApplyAsync(ProductFilterRequest filters, bool clearSearch = false)
    {
        var next = filters with
        {
            Page = 1,
            Search = clearSearch || string.IsNullOrWhiteSpace(_search) ? null : _search.Trim()
        };
        var path = next.ToMapPath();
        var changed = _path != path || _periodError is not null;
        _filters = next;
        _search = next.Search ?? string.Empty;
        _path = path;
        _periodError = null;
        var address = changed ? ReplaceCatalogPathAsync(Navigation, JS, path) : Task.CompletedTask;
        return Task.WhenAll(address, ReloadAsync());
    }

    private Task ChangePeriodAsync(RentalPeriod? period) => ApplyAsync(_filters with
    {
        Period = period,
        Sort = ProductFilterRequest.ResolveSort(_filters.Sort, period is not null)
    });

    private Task SearchAsync() => ApplyAsync(_filters);

    private Task AvailabilityChangedAsync(ChangeEventArgs args) =>
        ApplyAsync(_filters with { Available = args.Value is true ? true : null });

    private Task ClearSelectionAsync() =>
        ApplyAsync(new() { Period = _filters.Period, Sort = _filters.Sort }, clearSearch: true);

    private async Task ReloadAsync()
    {
        if (_disposed) return;
        var previous = _loading;
        using var request = new CancellationTokenSource();
        _loading = request;
        previous?.Cancel();
        var initial = InitialState;
        InitialState = null;
        _loadError = null;
        _catalog = new();
        _points = [];
        _withoutPin = 0;
        _selected = null;
        try
        {
            if (_periodError is not null) return;
            if (initial is not null && initial.Path == _path)
            {
                _catalog = initial.Catalog;
                return;
            }

            if (_ready) await UpdateMapAsync();
            if (request.IsCancellationRequested) return;
            var response = await ApiService.GetCatalogMapAsync(_filters, request.Token);
            if (_disposed || request.IsCancellationRequested) return;
            _catalog = response;
            if (!RendererInfo.IsInteractive)
                InitialState = new(_path!, response);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or System.Text.Json.JsonException or NotSupportedException)
        {
            if (!_disposed && !request.IsCancellationRequested)
                _loadError = "Nie udało się pobrać ofert. Sprawdź połączenie i spróbuj ponownie.";
        }
        finally
        {
            if (!_disposed && _loading == request && !request.IsCancellationRequested)
            {
                try { await RefreshPointsAsync(); }
                finally { if (_loading == request) _loading = null; }
            }
        }
    }

    private sealed record Position(double Lat, double Lon);
    private sealed record Point(CatalogShopDto Shop, double? Distance, bool Pinned);
    private Position? _position;
    private int _radius;
    private List<Point> _points = [];
    private int _withoutPin;
    private Guid? _selected;

    private static bool Valid(double? lat, double? lon) =>
        lat is >= -90 and <= 90 && lon is >= -180 and <= 180 && (lat != 0 || lon != 0);

    private Point ToPoint(CatalogShopDto shop)
    {
        if (shop.Lat is not { } lat || shop.Lon is not { } lon || !Valid(lat, lon))
            return new(shop, null, false);
        if (_position is null) return new(shop, null, true);

        const double degrees = Math.PI / 180;
        var a = Math.Pow(Math.Sin((lat - _position.Lat) * degrees / 2), 2) +
                Math.Cos(_position.Lat * degrees) * Math.Cos(lat * degrees) *
                Math.Pow(Math.Sin((lon - _position.Lon) * degrees / 2), 2);
        return new(shop, 12742 * Math.Asin(Math.Sqrt(Math.Clamp(a, 0, 1))), true);
    }

    private static string DistanceLabel(double km) => km switch
    {
        < 1 => $"{(int)(km * 1000)} m",
        < 10 => km.ToString("F1", Polish) + " km",
        _ => km.ToString("F0", Polish) + " km"
    };

    private static string ProductCount(int count)
    {
        var noun = count == 1 ? "produkt" :
            count % 10 is >= 2 and <= 4 && count % 100 is not (>= 12 and <= 14) ? "produkty" : "produktów";
        return $"{count} {noun}";
    }

    private string Price(CatalogShopDto shop) => shop.MinimumPrice is { } amount
        ? $"od {amount.PlnCompact()} {(_filters.Period is null ? "za dzień" : "za termin")}"
        : _filters.Period is null ? "Brak wolnego sprzętu" : "Brak w tym terminie";

    private static string Address(CatalogShopDto shop) =>
        string.Join(", ", new[] { shop.Address, shop.City, shop.Voivodeship }.Where(v => !string.IsNullOrWhiteSpace(v)));

    private async Task RefreshPointsAsync()
    {
        var points = _catalog.Shops.Where(shop => shop.ProductCount > 0).Select(ToPoint).ToList();
        _withoutPin = points.Count(p => !p.Pinned);
        var filtered = _radius > 0 ? points.Where(p => p.Distance <= _radius) : points;
        _points = [.. filtered.OrderByDescending(p => p.Pinned)
            .ThenBy(p => p.Distance)
            .ThenByDescending(p => p.Shop.AvailableCount > 0)
            .ThenBy(p => p.Shop.MinimumPrice ?? decimal.MaxValue)
            .ThenBy(p => p.Shop.TenantName, ShopNames)
            .ThenBy(p => p.Shop.TenantId)];
        if (!_points.Any(p => p.Shop.TenantId == _selected)) _selected = null;
        await UpdateMapAsync();
    }

    private Task ChangeRadiusAsync(ChangeEventArgs args)
    {
        _radius = _position is not null && int.TryParse(args.Value?.ToString(), out var km) && Radii.Contains(km) ? km : 0;
        return RefreshPointsAsync();
    }

    private Task ShowAllDistancesAsync()
    {
        _radius = 0;
        return RefreshPointsAsync();
    }

    private readonly string _owner = Guid.NewGuid().ToString("N");
    private DotNetObjectReference<Map>? _handle;
    private bool _ready;
    private bool _starting;
    private string? _positionToken;
    private string? _mapError;
    private bool _locating;
    private string? _locationError;
    private int _positionVersion;
    private int _revision;

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (!firstRender || _disposed) return;
        _handle = DotNetObjectReference.Create(this);
        await InitializeMapAsync();
        if (!_disposed) StateHasChanged();
    }

    private async Task InitializeMapAsync()
    {
        if (_disposed || _starting) return;
        _starting = true;
        _mapError = null;
        _positionToken = null;
        _ready = false;
        try
        {
            var version = _positionVersion;
            _ready = await JS.InvokeAsync<bool>("leafletMap.initMap", "rental-map", 52.0, 19.0, 6, _handle, _owner);
            if (_disposed) return;
            if (!_ready)
            {
                _mapError = "Nie udało się uruchomić mapy.";
                return;
            }
            var saved = await JS.InvokeAsync<Position?>("leafletMap.restoreUserLocation", "rental-map", _owner);
            if (_disposed || version != _positionVersion) return;
            if (saved is not null && Valid(saved.Lat, saved.Lon))
                _position = saved;
            else
            {
                _position = null;
                _radius = 0;
            }
            await RefreshPointsAsync();
        }
        catch (Exception ex) when (ex is JSException or OperationCanceledException or JSDisconnectedException)
        {
            if (!_disposed) MapFailed();
        }
        finally { _starting = false; }
    }

    private void MapFailed()
    {
        _ready = _locating = false;
        _mapError = "Nie udało się wyświetlić mapy.";
    }

    private async Task MapCommandAsync(string method, params object?[] args)
    {
        if (_disposed) return;
        try { await JS.InvokeVoidAsync($"leafletMap.{method}", args); }
        catch (Exception ex) when (ex is JSException or OperationCanceledException or JSDisconnectedException)
        {
            if (!_disposed) MapFailed();
        }
    }

    private Task UpdateMapAsync()
    {
        if (!_ready || _disposed) return Task.CompletedTask;
        var markers = _points.Where(p => p.Pinned).Select((point, index) => new
        {
            point.Shop.TenantId,
            point.Shop.TenantName,
            point.Shop.City,
            point.Shop.Lat,
            point.Shop.Lon,
            address = Address(point.Shop),
            point.Shop.PhoneNumber,
            point.Shop.ProductCount,
            point.Shop.AvailableCount,
            price = Price(point.Shop),
            badge = point.Shop.MinimumPrice is { } amount
                ? $"{(point.Shop.AvailableCount > 1 ? "od " : "")}{amount.PlnCompact()}{(_filters.Period is null ? "/dzień" : "")}"
                : null,
            ordinal = index + 1,
            distance = point.Distance.HasValue ? DistanceLabel(point.Distance.Value) : null,
            offerPath = OfferPath(point.Shop)
        }).ToArray();
        // One JS update owns both the markers and the radius. A stale completion
        // must never modify the next component mounted on the same DOM id.
        var view = new { radius = _radius, revision = ++_revision, selected = _selected };
        return MapCommandAsync("addShopMarkers", "rental-map", markers, _owner, view);
    }

    private Task LocateAsync()
    {
        if (_disposed || !_ready || _locating) return Task.CompletedTask;
        _locationError = null;
        _locating = true;
        return MapCommandAsync("requestGeolocation", "rental-map", _owner);
    }

    [JSInvokable]
    public async Task OnUserLocationChanged(double lat, double lon, string? token = null)
    {
        if (_disposed || _positionToken != token) return;
        if (!Valid(lat, lon))
        {
            OnGeolocationError("invalid", token);
            return;
        }
        _positionVersion++;
        _locating = false;
        _locationError = null;
        _position = new(lat, lon);
        await RefreshPointsAsync();
        if (!_disposed) StateHasChanged();
    }

    [JSInvokable]
    public void OnGeolocationError(string reason, string? token = null)
    {
        if (_disposed || _positionToken != token || (!_locating && _position is not null)) return;
        _locating = false;
        _locationError = "Nie udało się pobrać lokalizacji. Wskaż punkt na mapie.";
        StateHasChanged();
    }

    [JSInvokable]
    public void OnShopSelected(Guid tenantId, int revision)
    {
        if (_disposed || revision != _revision || !_points.Any(p => p.Shop.TenantId == tenantId)) return;
        _selected = tenantId;
        StateHasChanged();
    }

    private Task ShowOnMapAsync(CatalogShopDto shop)
    {
        if (!_ready) return Task.CompletedTask;
        _selected = shop.TenantId;
        return MapCommandAsync("focusShopMarker", "rental-map", shop.TenantId, shop.Lat, shop.Lon, 14, _owner);
    }

    private Task CenterAsync() => _position is not null && _ready
        ? MapCommandAsync("centerMap", "rental-map", _position.Lat, _position.Lon, 11, _owner)
        : Task.CompletedTask;

    private async Task ClearPositionAsync()
    {
        _positionVersion++;
        _position = null;
        _locating = false;
        _radius = 0;
        _locationError = null;
        // A browser callback already in transit must not restore a position
        // after the customer explicitly cleared it.
        _positionToken = Guid.NewGuid().ToString("N");
        await MapCommandAsync("clearUserLocation", "rental-map", _positionToken, _owner);
        await RefreshPointsAsync();
    }

    public async ValueTask DisposeAsync()
    {
        _disposed = true;
        _loading?.Cancel();
        if (_handle is null) return;
        try { await JS.InvokeVoidAsync("leafletMap.destroyMap", "rental-map", _owner); }
        catch (Exception ex) when (ex is JSException or JSDisconnectedException or OperationCanceledException) { }
        finally { _handle.Dispose(); }
    }
}
