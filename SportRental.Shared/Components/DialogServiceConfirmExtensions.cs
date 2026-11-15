using MudBlazor;

namespace SportRental.Shared.Components;

public static class DialogServiceConfirmExtensions
{
    public static Task<IDialogReference> ShowConfirmDialogAsync(
        this IDialogService dialogService,
        string title,
        string message,
        Func<Task> onConfirmAsync,
        string confirmText = "Usuń",
        string cancelText = "Anuluj",
        Color confirmColor = Color.Error)
    {
        ArgumentNullException.ThrowIfNull(dialogService);
        ArgumentNullException.ThrowIfNull(onConfirmAsync);

        var parameters = new DialogParameters<ConfirmActionDialog>
        {
            { x => x.Message, message },
            { x => x.ConfirmText, confirmText },
            { x => x.CancelText, cancelText },
            { x => x.ConfirmColor, confirmColor },
            { x => x.OnConfirmAsync, onConfirmAsync }
        };

        var options = new DialogOptions
        {
            CloseOnEscapeKey = true,
            MaxWidth = MaxWidth.ExtraSmall,
            FullWidth = true
        };

        return dialogService.ShowAsync<ConfirmActionDialog>(title, parameters, options);
    }
}
