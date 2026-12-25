using Microsoft.AspNetCore.Components;
using SportRental.Client.Helpers;
using SportRental.Client.Services;
using SportRental.Shared.Models;
using SportRental.Shared.Time;

namespace SportRental.Client.Pages;

public partial class CheckoutSuccess : IDisposable
{
    [SupplyParameterFromQuery(Name = "session_id")]
    public string? SessionId { get; set; }

    private sealed record Checking;
    private sealed record Unconfirmed(string Explanation, bool CanRetry);
    private sealed record Refunded;
    private sealed record Receipt(FinalizeSessionResponse Order, List<MyRentalDto> Rentals, bool CartNeedsAttention)
    {
        public string? Number => Order.MarketplaceOrderNumber ??
            Rentals.Select(rental => rental.MarketplaceOrderNumber).FirstOrDefault(n => !string.IsNullOrWhiteSpace(n));
    }

    private union Confirmation(Checking, Unconfirmed, Refunded, Receipt);

    private Confirmation _confirmation = new Checking();
    private CancellationTokenSource? _request;
    private string? _currentSession;
    private bool _refreshing;

    private string Title => _confirmation switch
    {
        Checking => "Sprawdzamy płatność",
        Unconfirmed => "Brak potwierdzenia rezerwacji",
        Refunded => "Płatność zwrócona",
        Receipt => "Potwierdzenie rezerwacji",
        null => "Status płatności"
    };

    protected override Task OnParametersSetAsync()
    {
        if (_request is not null && _currentSession == SessionId)
            return Task.CompletedTask;
        _currentSession = SessionId;
        return ConfirmReservationAsync();
    }

    private async Task ConfirmReservationAsync()
    {
        _request?.Cancel();
        _request?.Dispose();
        _request = new();
        var token = _request.Token;
        _refreshing = false;
        _confirmation = new Checking();

        if (string.IsNullOrWhiteSpace(_currentSession))
        {
            _confirmation = new Unconfirmed("Brakuje identyfikatora płatności. Sprawdź swoje wynajmy lub skontaktuj się z obsługą.", false);
            return;
        }

        var session = _currentSession;
        try
        {
            var order = await CheckoutFinalizationRetrier.FinalizeAsync(
                _ => ApiService.FinalizeCheckoutSessionAsync(session), cancellationToken: token);
            if (token.IsCancellationRequested)
                return;
            if (order is { Refunded: true })
            {
                _confirmation = new Refunded();
                return;
            }
            if (order is not { Success: true })
            {
                var explanation = string.IsNullOrWhiteSpace(order?.Message)
                    ? "Nie otrzymaliśmy potwierdzenia płatności. Sprawdź jej status przed ponownym zamówieniem."
                    : order.Message;
                _confirmation = new Unconfirmed(explanation, order?.Retryable ?? true);
                return;
            }

            // A confirmed order remains successful if the browser or a later
            // request for rental details fails. Neither retry starts a payment.
            await LoadReceiptAsync(order, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // The component was closed or the customer opened another receipt.
        }
    }

    private async Task RefreshReceiptAsync()
    {
        if (_refreshing || _confirmation is not Receipt receipt || _request is null)
            return;
        _refreshing = true;
        await LoadReceiptAsync(receipt.Order, _request.Token);
    }

    private async Task LoadReceiptAsync(FinalizeSessionResponse order, CancellationToken token)
    {
        var cartNeedsAttention = false;
        if (order.CartReference is { } reference)
        {
            try
            {
                cartNeedsAttention = await CartService.CompleteCheckoutAsync(reference) is not CartUpdated;
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or InvalidOperationException)
            {
                cartNeedsAttention = true;
            }
        }

        if (token.IsCancellationRequested)
            return;

        List<MyRentalDto> rentals = [];
        try
        {
            if (order.RentalIds is { Count: > 0 } || order.RentalId.HasValue || order.MarketplaceOrderId.HasValue)
            {
                var ids = order.RentalIds is { Count: > 0 } ? order.RentalIds.ToArray() :
                    order.RentalId is { } id ? [id] : Array.Empty<Guid>();
                rentals = SelectCompleteOrder(order,
                    await ApiService.GetRentalSelectionAsync(ids, order.MarketplaceOrderId, token));
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException or System.Text.Json.JsonException)
        {
            // The link to the customer's history remains available.
        }
        if (token.IsCancellationRequested)
            return;

        _confirmation = new Receipt(order, rentals, cartNeedsAttention);
        _refreshing = false;
    }

    // An old link may have no identifiers. Never guess from the customer's
    // latest rental, or label a partial list as the total for the whole order.
    private static List<MyRentalDto> SelectCompleteOrder(FinalizeSessionResponse order, List<MyRentalDto> history)
    {
        HashSet<Guid> expected = order.RentalIds is { Count: > 0 } ? [.. order.RentalIds]
            : !order.MarketplaceOrderId.HasValue && order.RentalId is { } rentalId ? [rentalId] : [];
        var selected = history
            .Where(rental => expected.Count > 0
                ? expected.Contains(rental.Id)
                : order.MarketplaceOrderId is { } id && id != Guid.Empty && rental.MarketplaceOrderId == id)
            .OrderBy(rental => rental.OrderSequence ?? int.MaxValue)
            .ThenBy(rental => rental.Id)
            .ToList();

        if (expected.Contains(Guid.Empty) || (expected.Count > 0 && !expected.SetEquals(selected.Select(r => r.Id))) ||
            selected.Any(r => r.OrderRentalCount > selected.Count) ||
            selected.Select(r => r.Id).Distinct().Count() != selected.Count)
            return [];
        return selected;
    }

    private static string TenantName(MyRentalDto rental) =>
        string.IsNullOrWhiteSpace(rental.TenantName) ? "Wypożyczalnia" : rental.TenantName;

    private static string PickupLocation(MyRentalDto rental) =>
        RentalPresentation.PickupLocation(rental) is { Length: > 0 } location
            ? location : "Adres odbioru znajdziesz w historii wynajmów.";

    private static string FormatDate(DateTime value) =>
        PolishRentalTime.FromUtc(value).ToString("dd.MM.yyyy, HH:mm");

    public void Dispose()
    {
        _request?.Cancel();
        _request?.Dispose();
    }
}
