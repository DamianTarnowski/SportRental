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
    private sealed record Receipt(FinalizeSessionResponse Order, List<MyRentalDto> Rentals, bool CartNeedsAttention, IReadOnlyList<PurchaseDto> Purchases)
    {
        public bool GoodsOnly => Order.PurchaseIds is { Count: > 0 } && !HasSelection(Order);
        public string? Number => !string.IsNullOrWhiteSpace(Order.MarketplaceOrderNumber)
            ? Order.MarketplaceOrderNumber
            : Rentals.Select(rental => rental.MarketplaceOrderNumber).FirstOrDefault(n => !string.IsNullOrWhiteSpace(n));
        public bool CanRefresh => CartNeedsAttention || Rentals.Count == 0 && HasSelection(Order) ||
            Order.PurchaseIds is { Count: > 0 } bought && Purchases.Count < bought.Count;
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
        Receipt { GoodsOnly: true } => "Dziękujemy za zakup",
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
        var token = _request.Token;
        _refreshing = true;
        try
        {
            await LoadReceiptAsync(receipt.Order, token, receipt);
        }
        finally
        {
            if (!token.IsCancellationRequested)
                _refreshing = false;
        }
    }

    private static bool HasSelection(FinalizeSessionResponse order)
    {
        if (order.MarketplaceOrderId == Guid.Empty)
            return false;
        if (order.RentalIds is { Count: > 0 } ids)
            return ids.Count <= CheckoutLimits.Shops && !ids.Contains(Guid.Empty) && ids.Distinct().Count() == ids.Count;
        return order.MarketplaceOrderId.HasValue || order.RentalId is { } id && id != Guid.Empty;
    }

    private static bool DetailsUnavailable(Exception ex) =>
        ex is HttpRequestException or OperationCanceledException or InvalidOperationException or IOException
            or System.Text.Json.JsonException or Microsoft.JSInterop.JSException or Microsoft.JSInterop.JSDisconnectedException;

    private async Task LoadReceiptAsync(FinalizeSessionResponse order, CancellationToken token, Receipt? previous = null)
    {
        var cartNeedsAttention = false;
        if ((previous is null || previous.CartNeedsAttention) && order.CartReference is { } reference && reference != Guid.Empty)
        {
            try
            {
                cartNeedsAttention = await CartService.CompleteCheckoutAsync(reference) is not CartUpdated;
                if (order.PurchaseIds is { Count: > 0 })
                    await Goods.CompletePaymentAsync(reference);
            }
            catch (Exception ex) when (DetailsUnavailable(ex))
            {
                cartNeedsAttention = true;
            }
        }

        if (token.IsCancellationRequested)
            return;

        // A cart-only retry leaves the loaded receipt intact, and vice versa.
        var rentals = previous?.Rentals ?? [];
        if (rentals.Count == 0 && HasSelection(order))
        {
            try
            {
                var ids = order.RentalIds is { Count: > 0 } ? order.RentalIds.ToArray() :
                    order.RentalId is { } id ? [id] : Array.Empty<Guid>();
                rentals = SelectCompleteOrder(order,
                    await ApiService.GetRentalSelectionAsync(ids, order.MarketplaceOrderId, token));
            }
            catch (Exception ex) when (DetailsUnavailable(ex))
            {
                // Leave the order number and the link to the customer's history available.
            }
        }

        var purchases = previous?.Purchases ?? [];
        if (order.PurchaseIds is { Count: > 0 } bought && purchases.Count < bought.Count)
        {
            try
            {
                purchases = [.. (await GoodsApi.ReadPurchasesAsync(token)).Where(p => bought.Contains(p.Id))];
            }
            catch (Exception ex) when (DetailsUnavailable(ex))
            {
                // Potwierdzenie zakupu przyszło też mailem, a listę można odświeżyć.
            }
        }

        if (!token.IsCancellationRequested)
            _confirmation = new Receipt(order, rentals, cartNeedsAttention, purchases);
    }

    // An old link may have no identifiers. Never guess from the customer's
    // latest rental, or label a partial list as the total for the whole order.
    private static List<MyRentalDto> SelectCompleteOrder(FinalizeSessionResponse order, List<MyRentalDto> history)
    {
        HashSet<Guid> expected = order.RentalIds is { Count: > 0 } ? [.. order.RentalIds]
            : !order.MarketplaceOrderId.HasValue && order.RentalId is { } rentalId ? [rentalId] : [];
        var selected = history
            .Where(rental => (expected.Count == 0 || expected.Contains(rental.Id)) &&
                (!order.MarketplaceOrderId.HasValue || rental.MarketplaceOrderId == order.MarketplaceOrderId))
            .OrderBy(rental => rental.OrderSequence ?? int.MaxValue)
            .ThenBy(rental => rental.Id)
            .ToList();

        if (expected.Contains(Guid.Empty) || (expected.Count > 0 && !expected.SetEquals(selected.Select(r => r.Id))) ||
            selected.Any(r => r.OrderRentalCount > selected.Count || r.OrderSequence > selected.Count) ||
            selected.Select(r => r.MarketplaceOrderId).Distinct().Count() > 1 ||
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
