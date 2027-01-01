using Microsoft.JSInterop;
using MudBlazor;
using SportRental.Client.Components;
using SportRental.Client.Services;
using SportRental.Shared.Models;
using SportRental.Shared.Time;

namespace SportRental.Client.Pages;

public partial class MyRentals
{
    private RentalHistoryRequest _filter = new();
    private RentalHistoryPage? _data;
    private List<Order> _orders = [];
    private IReadOnlyList<PurchaseDto> _purchases = [];
    private MobileViewport<MyRentals>? _viewport;
    private string _text = "";
    private bool _isMobile => Screen.Phone;

    private sealed record Order(Guid Id, List<MyRentalDto> Rentals)
    {
        public bool IsMarketplace => Rentals[0].MarketplaceOrderId.HasValue;
        public string Number => Rentals.FirstOrDefault(r => !string.IsNullOrWhiteSpace(r.MarketplaceOrderNumber))
            ?.MarketplaceOrderNumber ?? $"#{ShortCode(Id)}";
        public int Total => Math.Max(Rentals.Count, Rentals.Max(r => Math.Max(r.OrderRentalCount, r.OrderSequence ?? 0)));
        public decimal Fee => Rentals.Sum(r => r.TotalAmount);
        public decimal Deposit => Rentals.Sum(r => r.DepositAmount);
        public decimal Refunded => Rentals.Sum(r => r.ReturnDepositRefund ??
            (string.Equals(r.PaymentStatus, "DepositRefunded", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(r.PaymentStatus, "Refunded", StringComparison.OrdinalIgnoreCase)
                ? r.DepositAmount : 0m));
    }

    protected override Task LoadRouteAsync()
    {
        var next = ReadFilters();
        if (next == _filter && !Failed && (_data is not null || Loading))
            return Task.CompletedTask;
        _filter = next;
        _text = next.Search;
        return LoadRentalsAsync();
    }

    protected override async ValueTask OnReadyAsync()
    {
        _viewport = new MobileViewport<MyRentals>(JS, this);
        await _viewport.StartAsync();
        if (Disposed)
            return;
        try
        {
            _purchases = await Goods.ReadPurchasesAsync();
            if (!Disposed && _purchases.Count > 0)
                StateHasChanged();
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or System.Text.Json.JsonException or IOException)
        {
            // Lista wynajmów działa niezależnie od zakupów.
        }
    }

    [JSInvokable]
    public void OnScreenResize(bool isMobile)
    {
        if (!Disposed && _isMobile != isMobile)
        {
            Screen.Phone = isMobile;
            _ = InvokeAsync(StateHasChanged);
        }
    }

    private Task LoadRentalsAsync()
    {
        var request = _filter;
        return ReadAsync(
            ct => Api.GetRentalHistoryAsync(request, ct),
            page =>
            {
                _data = page;
                _filter = request with { Page = page.Page };
                _orders = [.. page.Items.GroupBy(r => r.MarketplaceOrderId ?? r.Id)
                    .Select(g => new Order(g.Key, [.. g.OrderBy(r => r.OrderSequence ?? int.MaxValue)]))];
            });
    }

    private void SubmitSearch() => Navigate(_filter with { Page = 1, Search = _text });
    private void ClearSearch() => Navigate(_filter with { Page = 1, Search = "" });
    private void SelectStatus(string status) => Navigate(_filter with { Page = 1, Status = status });
    private void Reset() => Navigate(new());

    private void Navigate(RentalHistoryRequest request)
    {
        _text = request.Search;
        if (request != _filter)
            Nav.NavigateTo(HistoryUrl(request));
    }

    private string DetailsUrl(MyRentalDto rental) => $"my-rentals/{rental.Id:D}" + _filter.QueryString();
    private string PageUrl(int page) => HistoryUrl(_filter with { Page = page });
    private static string WholeOrderUrl(Order order) => HistoryUrl(new()
    {
        Search = order.Number.StartsWith('#') ? order.Id.ToString("D") : order.Number
    });
    private static string ShortCode(Guid id) => id.ToString("N")[..8].ToUpperInvariant();
    private static string TenantName(MyRentalDto rental) =>
        string.IsNullOrWhiteSpace(rental.TenantName) ? "Wypożyczalnia" : rental.TenantName;
    private static string FormatDate(DateTime utc) => PolishRentalTime.FromUtc(utc).ToString("dd.MM.yyyy, HH:mm");
    private static string ReservationCount(int count) => count switch
    {
        1 => "1 rezerwacja",
        2 or 3 or 4 => $"{count} osobne rezerwacje",
        _ => $"{count} osobnych rezerwacji"
    };

    private async Task OpenReviewDialog(MyRentalDto rental)
    {
        var parameters = new DialogParameters
        {
            [nameof(ReviewDialog.RentalId)] = rental.Id,
            [nameof(ReviewDialog.Items)] = rental.Items,
            [nameof(ReviewDialog.OnSubmittedAsync)] = (Func<Task>)(async () =>
            {
                if (Disposed) return;
                await LoadRentalsAsync();
                if (!Disposed)
                    await InvokeAsync(StateHasChanged);
            })
        };
        var options = new DialogOptions { MaxWidth = MaxWidth.Small, FullWidth = true, CloseOnEscapeKey = true };
        await DialogService.ShowAsync<ReviewDialog>("Oceń wypożyczenie", parameters, options);
    }

    protected override async ValueTask DetachAsync()
    {
        if (_viewport is not null)
            await _viewport.DisposeAsync();
    }
}
