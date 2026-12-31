using Microsoft.AspNetCore.Components;
using Microsoft.EntityFrameworkCore;
using MudBlazor;
using SportRental.Admin.Components.Dialogs;
using SportRental.Admin.Services.Guards;
using SportRental.Admin.Services.Reports;
using SportRental.Admin.Services.Rentals;
using SportRental.Admin.Services.Search;
using SportRental.Shared.Services;
using SportRental.Shared.Components;
using SportRental.Shared.Formatting;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;
using SportRental.Shared.Time;

namespace SportRental.Admin.Components.Pages.Admin;

public partial class Payments : IDisposable
{
    [Inject] private ILogger<Payments> Logger { get; set; } = default!;
    [SupplyParameterFromQuery(Name = "view")] private string? WindowKey { get; set; }
    [SupplyParameterFromQuery(Name = "focus")] private string? Focus { get; set; }
    private Guid? _focusedId;
    [PersistentState(AllowUpdates = false)] public AdminPaymentsInitialSnapshot? InitialState { get; set; }

    public sealed record AdminPaymentsInitialSnapshot(
        Guid TenantId, bool IsSuperAdmin, string? WindowKey, PaymentOverview Overview,
        PaymentCounts Counts, List<PaymentRow> Rows, int Number, int Total, decimal? WindowAmount)
    {
        public DateTime MeasuredAtUtc { get; init; }
        public Guid? FocusedId { get; init; }
    }

    private AdminPaymentsInitialSnapshot _register = new(Guid.Empty, false, null, new(), new(), [], 1, 0, null);
    private PaymentSelection _filter = new PaymentSelection.All();
    private PaymentWindow? _window;
    private string? _search;
    private readonly LatestRead _load = new();
    private bool _initialized;
    private string? _listError;
    private int Pages => PaymentRegisterPage.Pages(_register.Total);
    private PaymentOverview Overview => _register.Overview;

    protected override Task OnParametersSetAsync()
    {
        var next = PaymentWindow.Parse(WindowKey);
        Guid? focusedId = Guid.TryParse(Focus, out var id) ? id : null;
        if (_initialized && _window == next && _focusedId == focusedId)
            return Task.CompletedTask;
        _window = next;
        _filter = new PaymentSelection.All();
        _focusedId = focusedId;
        _search = focusedId?.ToString("D");
        var initial = !_initialized;
        _initialized = true;
        return LoadPageAsync(1, initialize: initial, refreshSummary: true);
    }

    private Task Load() => LoadPageAsync(_register.Number, refreshSummary: true);
    private Task PageChangedAsync(int page) => LoadPageAsync(page);

    private Task SetFilter(PaymentSelection filter)
    {
        _filter = filter;
        return LoadPageAsync(1);
    }

    private Task ChangeSearchAsync(string? value)
    {
        _search = value;
        return LoadPageAsync(1, debounce: !string.IsNullOrWhiteSpace(value));
    }

    private Task LoadPageAsync(int page, bool initialize = false, bool refreshSummary = false, bool debounce = false)
    {
        _listError = null;
        var filter = _filter;
        var window = _window;
        var term = _search;
        var key = WindowKey;
        return _load.RunAsync(async ct =>
        {
            var (tenantId, superAdmin, _, _) = await ResolveCallerAsync();
            ct.ThrowIfCancellationRequested();

            if (tenantId == Guid.Empty && !superAdmin)
                return new AdminPaymentsInitialSnapshot(Guid.Empty, false, null, new(), new(), [], 1, 0, null);

            if (initialize && InitialState is { } snapshot && snapshot.TenantId == tenantId
                && snapshot.IsSuperAdmin == superAdmin && snapshot.WindowKey == key && snapshot.FocusedId == _focusedId)
            {
                InitialState = null;
                return snapshot;
            }

            await using var db = await DbFactory.CreateDbContextAsync(ct);
            if (tenantId != Guid.Empty)
                db.RequireTenant(tenantId);
            else
                db.EnableSystemCrossTenantAccess();

            var now = Clock.GetUtcNow().UtcDateTime;
            var known = !refreshSummary && _register.TenantId == tenantId && _register.IsSuperAdmin == superAdmin
                && _register.MeasuredAtUtc > now.AddMinutes(-2)
                && _register.MeasuredAtUtc.ToPolishTime().Date == now.ToPolishTime().Date ? Overview : null;
            var result = await PaymentRegister.ReadAsync(
                db, filter, window, term, page, now, known, ct);
            var rows = await ToRowsAsync(db, result.Entries, ct);
            return new AdminPaymentsInitialSnapshot(tenantId, superAdmin, key, result.Overview, result.Counts, rows,
                result.Number, result.Total, result.WindowAmount)
            {
                MeasuredAtUtc = known is null || window is not null ? now : _register.MeasuredAtUtc,
                FocusedId = _focusedId
            };
        }, result =>
        {
            _register = result;
            if (initialize && !RendererInfo.IsInteractive)
                InitialState = result;
        }, ex =>
        {
            Logger.LogError(ex, "Unable to load payment list");
            _listError = "Nie udało się odczytać płatności.";
        }, debounce);
    }

    public void Dispose() => _load.Dispose();

    private Task CollectDamagePayment(DamageBalance balance)
    {
        var parameters = new DialogParameters<MarkAsPaidDialog>
        {
            { x => x.Damage, balance },
            { x => x.OnConfirmAsync, method => ApplyDamageAsync(balance, new DamageAction.Collect(method)) }
        };
        return DialogService.ShowAsync<MarkAsPaidDialog>("Rozliczenie szkody", parameters,
            new DialogOptions { MaxWidth = MaxWidth.ExtraSmall, FullWidth = true });
    }

    private Task ReverseDamagePayment(DamageBalance balance, DamageReceipt receipt) =>
        DialogService.ShowConfirmDialogAsync(
            title: "Cofnięcie dopłaty za szkodę",
            message: $"Wycofać zapis dopłaty {receipt.Amount.Pln()} za szkodę dla wynajmu #{balance.RentalId.ToString()[..8].ToUpperInvariant()}? " +
                     "Kwota wróci do należności. Jeśli klient już zapłacił, najpierw zwróć pieniądze w punkcie.",
            onConfirmAsync: () => ApplyDamageAsync(balance, new DamageAction.Reverse(receipt.Id)),
            confirmText: "Cofnij dopłatę", cancelText: "Zamknij", confirmColor: Color.Warning);

    private async Task ApplyDamageAsync(DamageBalance balance, DamageAction action)
    {
        try
        {
            var (shop, superAdmin, actor, name) = await ResolveCallerAsync();
            var result = await DamageSettlement.ApplyAsync(DbFactory, superAdmin && shop == Guid.Empty ? balance.TenantId : shop,
                balance, action, Clock.GetUtcNow().UtcDateTime, actor, name);
            if (result is PaymentNotRecorded refused)
                Snackbar.Add(refused.Reason, Severity.Warning);
            else
                Snackbar.Add(action is DamageAction.Collect
                    ? $"Zapisano dopłatę za szkodę {balance.Due.Pln()}."
                    : "Cofnięto dopłatę za szkodę.", Severity.Success);
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Unable to confirm damage settlement for rental {RentalId}", balance.RentalId);
            Snackbar.Add("Nie udało się potwierdzić zapisu dopłaty. Sprawdź saldo przed kolejną próbą.", Severity.Warning);
        }
        await Load();
        await InvokeAsync(StateHasChanged);
    }

    private static async Task<List<PaymentRow>> ToRowsAsync(
        ApplicationDbContext db, List<RegisterEntry> entries, CancellationToken ct)
    {
        if (entries.Count == 0)
            return [];

        var rentalIds = entries.Select(e => e.Rental.Id).ToArray();
        var invoices = await db.Invoices.AsNoTracking()
            .Where(i => i.RentalId != null && rentalIds.Contains(i.RentalId.Value) && i.Status != InvoiceStatus.Cancelled)
            .OrderByDescending(i => i.IssuedAtUtc).ThenBy(i => i.Id)
            .Select(i => new
            {
                i.TenantId, RentalId = i.RentalId!.Value, i.Id, i.Number, i.KsefStatus, i.KsefNumber, i.KsefLastError,
                HasUpo = i.KsefUpoStoragePath != null && i.KsefUpoStoragePath != ""
            })
            .ToListAsync(ct);
        var invoiceMap = invoices.GroupBy(i => (i.TenantId, i.RentalId)).ToDictionary(g => g.Key, g => g.First());

        return entries.Select(entry =>
        {
            var r = entry.Rental;
            var paid = RentalGuards.GetPaidAmount(r);
            var fullyPaid = RentalGuards.IsRentalPaid(r);
            var outstanding = RentalGuards.GetOutstandingAmount(r);
            var deposit = RentalGuards.IsDepositCollected(r);
            var (label, color) = (fullyPaid, paid > 0m, deposit, r.Status, entry.Overdue) switch
            {
                (_, _, _, RentalStatus.Cancelled, _) => ("Anulowane", Color.Default),
                (_, _, _, RentalStatus.Draft, _)     => ("Szkic", Color.Default),
                (true, _, _, _, _) when outstanding > 0m => ("Szkoda do rozliczenia", Color.Warning),
                (true, _, _, _, _)                   => ("Opłacone", Color.Success),
                (_, true, _, _, _)                   => ("Częściowo opłacone", Color.Warning),
                (_, _, true, _, _)                   => ("Depozyt pobrany", Color.Info),
                (_, _, _, _, true)                   => ("Zaległe", Color.Error),
                _                                    => ("Oczekuje", Color.Warning)
            };
            var invoice = invoiceMap.GetValueOrDefault((r.TenantId, r.Id));
            return new PaymentRow(
                r.Id, r.TenantId, entry.CustomerName, r.TotalAmount, r.DepositAmount, paid,
                outstanding, r.StartDateUtc.ToPolishTime(), r.PaidAtUtc, r.DepositPaidAtUtc,
                r.Status, fullyPaid, paid > 0m, deposit, entry.Overdue, r.PaymentMethod, label, color,
                invoice?.Id, invoice?.Number, invoice?.KsefStatus ?? KsefSubmissionStatus.NotSent,
                invoice?.KsefNumber, invoice?.HasUpo == true, invoice?.KsefLastError, entry.Contribution, RefundQuote.Capture(r, entry.VoucherAmount),
                r.PendingRefund?.AttemptId, RentalRefunds.Notice(r), DamageBalance.Capture(r));
        }).ToList();
    }
}
