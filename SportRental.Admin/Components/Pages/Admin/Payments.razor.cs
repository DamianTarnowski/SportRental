using Microsoft.AspNetCore.Components;
using Microsoft.EntityFrameworkCore;
using MudBlazor;
using SportRental.Admin.Services.Guards;
using SportRental.Admin.Services.Reports;
using SportRental.Admin.Services.Rentals;
using SportRental.Admin.Services.Search;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;
using SportRental.Shared.Time;

namespace SportRental.Admin.Components.Pages.Admin;

public partial class Payments : IDisposable
{
    [Inject] private ILogger<Payments> Logger { get; set; } = default!;
    [SupplyParameterFromQuery(Name = "view")] private string? WindowKey { get; set; }
    [PersistentState(AllowUpdates = false)] public AdminPaymentsInitialSnapshot? InitialState { get; set; }

    public sealed record AdminPaymentsInitialSnapshot(
        Guid TenantId, bool IsSuperAdmin, string? WindowKey, PaymentOverview Overview,
        PaymentCounts Counts, List<PaymentRow> Rows, int Number, int Total, decimal? WindowAmount);

    private AdminPaymentsInitialSnapshot _register = new(Guid.Empty, false, null, new(), new(), [], 1, 0, null);
    private PaymentSelection _filter = new PaymentSelection.All();
    private PaymentWindow? _window;
    private string? _search;
    private CancellationTokenSource? _request;
    private bool _initialized;
    private bool _disposed;
    private string? _listError;
    private int Pages => PaymentRegisterPage.Pages(_register.Total);
    private PaymentOverview Overview => _register.Overview;

    protected override Task OnParametersSetAsync()
    {
        var next = PaymentWindow.Parse(WindowKey);
        if (_initialized && _window == next)
            return Task.CompletedTask;
        _window = next;
        _filter = new PaymentSelection.All();
        _search = null;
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

    private async Task LoadPageAsync(int page, bool initialize = false, bool refreshSummary = false, bool debounce = false)
    {
        if (_disposed) return;
        using var request = new CancellationTokenSource();
        var previous = _request;
        _request = request;
        previous?.Cancel();
        var ct = request.Token;
        _listError = null;
        try
        {
            if (debounce)
                await Task.Delay(TimeSpan.FromMilliseconds(225), ct);
            var (tenantId, superAdmin, _, _) = await ResolveCallerAsync();
            ct.ThrowIfCancellationRequested();

            if (tenantId == Guid.Empty && !superAdmin)
            {
                _register = new(Guid.Empty, false, null, new(), new(), [], 1, 0, null);
                return;
            }

            if (initialize && InitialState is { } snapshot && snapshot.TenantId == tenantId
                && snapshot.IsSuperAdmin == superAdmin && snapshot.WindowKey == WindowKey)
            {
                InitialState = null;
                _register = snapshot;
                return;
            }

            await using var db = await DbFactory.CreateDbContextAsync(ct);
            if (tenantId != Guid.Empty)
                db.RequireTenant(tenantId);
            else
                db.EnableSystemCrossTenantAccess();

            var known = !refreshSummary && _register.TenantId == tenantId && _register.IsSuperAdmin == superAdmin
                ? Overview : null;
            var result = await PaymentRegister.ReadAsync(
                db, _filter, _window, _search, page, DateTime.UtcNow, known, ct);
            var rows = await ToRowsAsync(db, result.Entries, ct);
            if (!ReferenceEquals(request, _request) || _disposed)
                return;

            _register = new(tenantId, superAdmin, WindowKey, result.Overview, result.Counts, rows,
                result.Number, result.Total, result.WindowAmount);

            if (initialize && !RendererInfo.IsInteractive)
                InitialState = _register;
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!request.IsCancellationRequested)
            {
                Logger.LogError(ex, "Unable to load payment list");
                _listError = "Nie udało się odczytać płatności.";
            }
        }
        finally
        {
            if (ReferenceEquals(_request, request))
                _request = null;
        }
    }

    public void Dispose()
    {
        _disposed = true;
        _request?.Cancel();
    }

    private static async Task<List<PaymentRow>> ToRowsAsync(
        ApplicationDbContext db, List<RegisterEntry> entries, CancellationToken ct)
    {
        if (entries.Count == 0)
            return [];

        var rentalIds = entries.Select(e => e.Rental.Id).ToArray();
        var invoices = await db.Invoices.AsNoTracking()
            .Where(i => rentalIds.Contains(i.RentalId) && i.Status != InvoiceStatus.Cancelled)
            .OrderByDescending(i => i.IssuedAtUtc).ThenBy(i => i.Id)
            .Select(i => new
            {
                i.TenantId, i.RentalId, i.Id, i.Number, i.KsefStatus, i.KsefNumber, i.KsefLastError,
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
                invoice?.KsefNumber, invoice?.HasUpo == true, invoice?.KsefLastError, entry.Contribution, FeeToCollect.Capture(r));
        }).ToList();
    }
}
