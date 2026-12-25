using Microsoft.AspNetCore.Components.Web;
using Microsoft.EntityFrameworkCore;
using MudBlazor;
using SportRental.Admin.Services.Guards;
using SportRental.Admin.Services.Rentals;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;
using SportRental.Shared.Time;

namespace SportRental.Admin.Components.Pages.Admin;

public partial class Rentals
{
    private Customer? _selectedCustomer;
    private Dictionary<Guid, string> _productNames = [];
    private Dictionary<Guid, int> _suggestionStock = [];
    private int _suggestionRequest;
    private bool _choosing;

    private void SelectCustomer(Customer? customer)
    {
        if (!dialogOpen || _disposed || _saving || HasCustody)
            return;
        _selectedCustomer = customer;
        editModel.CustomerId = customer?.Id ?? Guid.Empty;
    }

    private async Task<IEnumerable<Customer>> SearchCustomers(string? value, CancellationToken ct)
    {
        var tenant = CurrentTenantId();
        if (!dialogOpen || _disposed || tenant == Guid.Empty)
            return [];
        var session = _openRequest;
        try
        {
            await using var db = await DbFactory.CreateTenantDbContextAsync(tenant, ct);
            var results = await CounterLookup.CustomersAsync(db, value, ct);
            return session == _openRequest && dialogOpen && !_disposed && !ct.IsCancellationRequested ? results : [];
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return []; }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Unable to load counter customer suggestions for {TenantId}", tenant);
            if (!_disposed && session == _openRequest && !ct.IsCancellationRequested)
                Snackbar.Add("Nie udało się odczytać klientów. Spróbuj wyszukać ponownie.", Severity.Warning);
            return [];
        }
    }

    private async Task<IEnumerable<Product>> SearchProducts(string? text, CancellationToken ct)
    {
        var tenant = CurrentTenantId();
        if (!dialogOpen || _disposed || tenant == Guid.Empty)
            return [];
        var session = _openRequest;
        var request = ++_suggestionRequest;
        var excluded = editModel.Id == Guid.Empty ? (Guid?)null : editModel.Id;
        var issued = HasCustody;
        var period = SelectedPeriod;
        try
        {
            await using var db = await DbFactory.CreateTenantDbContextAsync(tenant, ct);
            var results = await CounterLookup.ProductsAsync(db, text, ct);
            Dictionary<Guid, int> available = [];
            if (period is RentalPeriod window && results.Count != 0)
            {
                var (inventory, current) = await CounterLookup.AvailabilityAsync(
                    db, tenant, [.. results.Select(p => p.Id)], window, excluded, issued, Clock.GetUtcNow().UtcDateTime, ct);
                foreach (var product in results)
                {
                    var free = inventory.Free(product.Id, product.AvailableQuantity);
                    available[product.Id] = current is null ? free : Math.Min(free, current.GetValueOrDefault(product.Id));
                }
            }

            if (request != _suggestionRequest || session != _openRequest || !dialogOpen || _disposed || ct.IsCancellationRequested)
                return [];
            _suggestionStock = available;
            return results;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return []; }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Unable to load counter equipment suggestions for {TenantId}", tenant);
            if (!_disposed && request == _suggestionRequest && session == _openRequest && !ct.IsCancellationRequested)
                Snackbar.Add("Nie udało się sprawdzić sprzętu. Spróbuj wyszukać ponownie.", Severity.Warning);
            return [];
        }
    }

    private int? SuggestedFree(Guid productId)
    {
        if (!_suggestionStock.TryGetValue(productId, out var free))
            return null;
        var inBasket = editItems.Where(i => i.ProductId == productId).Sum(i => (long)i.Quantity);
        return (int)Math.Max(0, free - inBasket);
    }

    private closed record class ProductChoice
    {
        internal sealed record FromList(Guid Id) : ProductChoice;
        internal sealed record BySku(string Code, int Quantity) : ProductChoice;
        internal sealed record Scanned(Guid? Id, string? Code) : ProductChoice;
    }

    private Task AddItemBySku() => string.IsNullOrWhiteSpace(skuInput)
        ? Task.CompletedTask : ChooseAsync(new ProductChoice.BySku(skuInput.Trim(), skuQty));

    private Task OnSkuKeyUp(KeyboardEventArgs args) =>
        args.Key == "Enter" ? AddItemBySku() : Task.CompletedTask;

    private Task OnQrScanned(string code)
    {
        if (!_continuousScan)
            _showScanner = false;
        var (type, id, sku) = SportRental.Admin.Services.QrCode.SimpleQrCodeGenerator.ParseQrCodeData(code);
        return ChooseAsync(new ProductChoice.Scanned(id, type == "Barcode" ? sku : null));
    }

    private Task SelectProduct(Product? product)
    {
        selectedProduct = null;
        return product is null ? Task.CompletedTask : ChooseAsync(new ProductChoice.FromList(product.Id));
    }

    private async Task ChooseAsync(ProductChoice choice)
    {
        var tenant = CurrentTenantId();
        if (_disposed || _saving || _choosing || !dialogOpen || HasCustody || tenant == Guid.Empty)
            return;
        var session = _openRequest;
        _choosing = true;
        try
        {
            var (id, code) = choice switch
            {
                ProductChoice.FromList pick => ((Guid?)pick.Id, (string?)null),
                ProductChoice.BySku sku => ((Guid?)null, sku.Code),
                ProductChoice.Scanned scan => (scan.Id, scan.Code)
            };
            await using var db = await DbFactory.CreateTenantDbContextAsync(tenant);
            var product = await CounterLookup.ByCodeAsync(db, id, code, default);
            if (_disposed || !dialogOpen || session != _openRequest) return;
            if (product is null || !StockCustody.CanRent(product))
            {
                Snackbar.Add("Nie znaleziono dostępnego sprzętu. Sprawdź kod lub wyszukaj produkt po nazwie.", Severity.Warning);
                return;
            }

            if (!productsDict.ContainsKey(product.Id))
            {
                var rules = await db.PriceRules.AsNoTracking().Where(r => r.ProductId == product.Id && r.IsActive)
                    .ToArrayAsync();
                if (_disposed || !dialogOpen || session != _openRequest) return;
                _pricing.AddProduct(product.Id, rules);
            }
            productsDict[product.Id] = product;
            if (choice is ProductChoice.FromList)
                selectedProduct = product;

            // Suggestions are a preview. Recheck the selected product together
            // with the lines in this draft before enabling the add button.
            await UpdateReservedMap();
            if (_disposed || !dialogOpen || session != _openRequest || _inventory is null) return;

            switch (choice)
            {
                case ProductChoice.FromList:
                    break;
                case ProductChoice.BySku typed:
                    if (TryAddProduct(product, typed.Quantity, GetAvail(product.Id)) && skuInput?.Trim() == typed.Code)
                    {
                        skuQty = 1;
                        skuInput = string.Empty;
                    }
                    break;
                case ProductChoice.Scanned:
                    if (TryAddProduct(product, 1, GetAvail(product.Id), merge: true))
                        Snackbar.Add($"Dodano: {product.Name}", Severity.Success);
                    break;
            }
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Unable to add equipment to counter draft for {TenantId}", tenant);
            if (!_disposed && dialogOpen && session == _openRequest)
                Snackbar.Add("Nie udało się wczytać produktu. Wybierz go ponownie.", Severity.Warning);
        }
        finally
        {
            if (session == _openRequest) _choosing = false;
        }
    }
}
