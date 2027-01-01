using System.Security.Claims;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.EntityFrameworkCore;
using MudBlazor;
using SportRental.Admin.Components.Dialogs;
using SportRental.Admin.Services.Logging;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;
using SportRental.Infrastructure.Tenancy;
using SportRental.Shared.Formatting;

namespace SportRental.Admin.Services.Rentals;

/// <summary>Zapłata przyjmowana przez obsługę: okno z metodą, zapis, dziennik i kalendarz. Wspólna dla Wynajmów i Wydań.</summary>
public sealed class PaymentDesk(
    IDbContextFactory<ApplicationDbContext> factory, IDialogService dialogs, ISnackbar snackbar, AuthenticationStateProvider auth,
    IAuditLogger audit, IGoogleCalendarService calendar, TimeProvider clock, ILogger<PaymentDesk> logger)
{
    /// <param name="refresh">Odświeża listę także po odmowie, bo wtedy na ekranie są nieaktualne kwoty.</param>
    public Task OpenAsync(Rental rental, Func<Task> refresh)
    {
        var fee = FeeToCollect.Capture(rental);
        return dialogs.ShowAsync<MarkAsPaidDialog>("Płatność", new DialogParameters<MarkAsPaidDialog>
        {
            { x => x.Rental, new Rental { Id = fee.RentalId, TotalAmount = fee.Due } },
            { x => x.OnConfirmAsync, method => RecordAsync(fee, method, refresh) }
        }, new DialogOptions { MaxWidth = MaxWidth.ExtraSmall, FullWidth = true });
    }

    private async Task RecordAsync(FeeToCollect fee, string method, Func<Task> refresh)
    {
        var recorded = false;
        try
        {
            await using var db = await factory.CreateTenantDbContextAsync(fee.TenantId);
            if (await CounterPayment.RecordAsync(db, fee, method, clock.GetUtcNow().UtcDateTime) is PaymentNotRecorded refused)
            {
                snackbar.Add(refused.Reason, Severity.Warning);
                return;
            }

            recorded = true;
#pragma warning disable BL0013 // Pytamy w chwili zapisu, więc nie ma czego odświeżać.
            var user = (await auth.GetAuthenticationStateAsync()).User;
#pragma warning restore BL0013
            await audit.LogTenantActionAsync(fee.TenantId, "PaymentMarkedPaid", nameof(Rental), fee.RentalId,
                $"Oznaczono wypożyczenie {fee.RentalId} jako opłacone ({method})",
                Guid.TryParse(user.FindFirstValue(ClaimTypes.NameIdentifier), out var userId) ? userId : null, user.Identity?.Name);
            if (!await db.Tenants.AnyAsync(t => t.Id == fee.TenantId && t.IsDemo))
                await SyncCalendarAsync(fee.RentalId);

            snackbar.Add($"Zapisano wpłatę {fee.Due.Pln()}.", Severity.Success);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Unable to complete payment processing for {RentalId}", fee.RentalId);
            snackbar.Add(recorded ? "Wpłata zapisana. Nie udało się odświeżyć wszystkich danych."
                                  : "Nie udało się potwierdzić wpłaty. Sprawdź saldo przed kolejną próbą.", Severity.Warning);
        }
        finally
        {
            await refresh();
        }
    }

    private async Task SyncCalendarAsync(Guid rentalId)
    {
        try
        {
            await calendar.SyncRentalAsync(rentalId);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Synchronizacja Google Calendar nie powiodła się dla wynajmu {RentalId}", rentalId);
        }
    }
}
