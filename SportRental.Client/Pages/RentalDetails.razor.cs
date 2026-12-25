using Microsoft.AspNetCore.Components;
using MudBlazor;
using SportRental.Client.Components;
using SportRental.Client.Helpers;
using SportRental.Shared.Components;
using SportRental.Shared.Models;
using SportRental.Shared.Time;

namespace SportRental.Client.Pages;

public partial class RentalDetails
{
    [Parameter]
    public Guid Id { get; set; }

    private MyRentalDto? _rental;
    private Guid? _cancelling;
    private string? _actionError;
    private string BackUrl => HistoryUrl(ReadFilters());

    protected override Task LoadRouteAsync()
    {
        _actionError = null;
        return LoadRentalAsync();
    }

    private Task LoadRentalAsync()
    {
        var requested = Id;
        _rental = null;
        return ReadAsync(
            ct => Api.GetRentalSelectionAsync([requested], ct: ct),
            items => _rental = items.FirstOrDefault(r => r.Id == requested));
    }

    private Task CancelRentalAsync()
    {
        if (Disposed || _rental is not { CanCancel: true } target || _cancelling.HasValue)
            return Task.CompletedTask;
        var pickup = PolishRentalTime.FromUtc(target.StartDateUtc);
        return DialogService.ShowConfirmDialogAsync(
            title: "Anulowanie wypożyczenia",
            message: $"Czy anulować rezerwację w punkcie {TenantName(target)} z odbiorem {pickup:dd.MM.yyyy, HH:mm}?",
            onConfirmAsync: () => ConfirmCancellationAsync(target),
            confirmText: "Anuluj rezerwację",
            cancelText: "Zachowaj rezerwację",
            confirmColor: Color.Error);
    }

    private async Task ConfirmCancellationAsync(MyRentalDto target)
    {
        // The confirmation may outlive this route. Never read a new Id from
        // the page and cancel a different booking than the one in the dialog.
        if (Disposed || _cancelling.HasValue || Id != target.Id ||
            !ReferenceEquals(_rental, target) || !target.CanCancel)
            return;

        _cancelling = target.Id;
        _actionError = null;
        await InvokeAsync(StateHasChanged);
        try
        {
            var result = await Api.RequestCancellationAsync(target.Id);
            if (Disposed || Id != target.Id)
                return;
            switch (result)
            {
                case BookingCancelled:
                    Snackbar.Add("Wypożyczenie zostało anulowane.", Severity.Success);
                    break;
                case ReservationRefused refusal:
                    _actionError = refusal.Message;
                    break;
                case CancellationUnconfirmed:
                case null:
                    _actionError = "Nie otrzymaliśmy potwierdzenia anulowania. Sprawdź aktualny status przed kolejną próbą.";
                    break;
            }
            await LoadRentalAsync();
        }
        finally
        {
            _cancelling = null;
            if (!Disposed)
                await InvokeAsync(StateHasChanged);
        }
    }

    private static bool CanReview(MyRentalDto rental) => RentalPresentation.CanReview(rental);

    private async Task OpenReviewDialog()
    {
        if (_rental == null) return;

        var parameters = new DialogParameters
        {
            [nameof(ReviewDialog.RentalId)] = _rental.Id,
            [nameof(ReviewDialog.Items)] = _rental.Items,
            [nameof(ReviewDialog.OnSubmittedAsync)] = (Func<Task>)(async () =>
            {
                if (Disposed) return;
                await LoadRentalAsync();
                if (!Disposed) await InvokeAsync(StateHasChanged);
            })
        };
        var options = new DialogOptions { MaxWidth = MaxWidth.Small, FullWidth = true, CloseOnEscapeKey = true };
        await DialogService.ShowAsync<ReviewDialog>("Oceń wypożyczenie", parameters, options);
    }

    private static string Moment(DateTime value) =>
        PolishRentalTime.FromUtc(value).ToString("dd.MM.yyyy, HH:mm", System.Globalization.CultureInfo.InvariantCulture);

    private static int GetStatusIndex(string status)
    {
        return status.ToLowerInvariant() switch
        {
            "draft" => 0,
            "pending" or "reserved" => 1,
            "confirmed" => 2,
            "active" or "onrent" => 3,
            "completed" or "returned" => 4,
            _ => 0
        };
    }

    private static string GetStatusDescription(string status)
    {
        return status.ToLowerInvariant() switch
        {
            "draft" => "Wypożyczenie jest przygotowywane.",
            "pending" => "Wypożyczenie oczekuje na potwierdzenie.",
            "confirmed" => "Wypożyczenie jest potwierdzone. Odbierz sprzęt w wyznaczonym terminie.",
            "active" => "Wypożyczenie jest aktywne. Sprzęt został wydany i jest w użyciu.",
            "completed" => "Sprzęt został zwrócony, a wypożyczenie zakończone.",
            "cancelled" or "canceled" => "Wypożyczenie zostało anulowane.",
            // Obsługa wyłącznie historycznych wartości przechowywanych jako tekst.
            "reserved" => "Wypożyczenie zostało zarezerwowane.",
            "onrent" => "Sprzęt jest obecnie wypożyczony.",
            "returned" => "Sprzęt został zwrócony. Wypożyczenie zostało zakończone.",
            "overdue" => "Termin zwrotu sprzętu minął. Prosimy o kontakt.",
            _ => "Status nieznany"
        };
    }

    private static string TenantName(MyRentalDto rental) =>
        string.IsNullOrWhiteSpace(rental.TenantName) ? "Wypożyczalnia" : rental.TenantName;
}
