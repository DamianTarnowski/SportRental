using Microsoft.AspNetCore.Components;
using MudBlazor;
using SportRental.Client.Services;
using SportRental.Shared.Models;
using SportRental.Shared.Time;
using CartModel = SportRental.Shared.Models.Cart;

namespace SportRental.Client.Pages;

public partial class Checkout
{
    private PaymentQuoteResponse? _quote;
    private CheckoutPrice? _displayedPrice;
    private string? _quoteError;
    private string? _priceNotice;
    private int _quoteVersion;
    private bool _readingQuote;
    private bool _cartReady;
    private bool _lastQuoteWasPreview;
    private bool _checkingPromotion;
    private bool _removingItem;
    private bool _disposed;
    private bool OrderLocked => _isSubmitting || _isPaymentInProgress;
    private bool CheckoutBusy => _disposed || OrderLocked || _readingQuote || _checkingPromotion || _removingItem;
    private bool SubmitDisabled => CheckoutBusy || _isLookupInProgress || _profileNeedsReload.HasValue || !AllLegalAccepted ||
        _cart.Items.Count == 0 || _hasInvalidGroups || _displayedPrice is null || _quote is not { IsPreview: false } || _quoteError is not null;

    /// <summary>Powód wyszarzonego przycisku, którego nie widać w innym miejscu strony.</summary>
    private string? SubmitHint => !SubmitDisabled || CheckoutBusy || _isLookupInProgress || _quoteError is not null || _hasInvalidGroups ? null
        : _quote is not { IsPreview: false } ? "Uzupełnij dane kontaktowe, a potwierdzimy cenę."
        : !AllLegalAccepted ? "Zaznacz zgody powyżej, żeby zapłacić." : null;

    private GoodsOrder _goods = null!;
    private string? _goodsNotice;
    private decimal DueNow => (_quote?.DepositAmount ?? 0m) + _goods.Total;

    private void ClearGoodsNotice() => _goodsNotice = null;

    private void OnGoodsChanged() => _ = InvokeAsync(() =>
    {
        if (!_disposed) StateHasChanged();
    });

    private void OnCartChanged(object? sender, EventArgs e)
    {
        if (_disposed || OrderLocked || _removingItem)
            return;

        _ = InvokeAsync(async () =>
        {
            if (_disposed || OrderLocked || _removingItem)
                return;
            ReloadCart();
            await RefreshPaymentSummaryAsync();
        });
    }

    private void ReloadCart()
    {
        _cart = CartService.GetCart();
        _hasInvalidGroups = HasInvalidGroups(_cart);
    }

    private async Task RemoveFromCart(Guid productId)
    {
        if (CheckoutBusy)
            return;
        _removingItem = true;
        try
        {
            var outcome = await CartService.RemoveFromCartAsync(productId);
            if (_disposed)
                return;
            ReloadCart();
            await ReadQuoteAsync(customerEdit: true);
            if (_disposed) return;
            if (outcome.Problem is { } problem)
                Snackbar.Add(problem, Severity.Warning);
            else
                Snackbar.Add("Produkt usunięty z zamówienia", Severity.Info);
        }
        finally
        {
            _removingItem = false;
        }
    }

    private static bool HasInvalidGroups(CartModel cart)
    {
        if (cart.Items.Count == 0)
            return false;

        return cart.Items
            .GroupBy(item => item.TenantId)
            .Any(group =>
            {
                if (group.Key == Guid.Empty)
                    return true;
                var first = group.First();
                return group.Skip(1).Any(item =>
                    item.StartDate != first.StartDate ||
                    item.EndDate != first.EndDate ||
                    item.RentalType != first.RentalType ||
                    item.HoursRented != first.HoursRented);
            });
    }

    private Task RefreshPaymentSummaryAsync() => ReadQuoteAsync(customerEdit: false);

    private async Task ReadQuoteAsync(bool customerEdit)
    {
        if (_disposed)
            return;
        var version = ++_quoteVersion;
        _readingQuote = true;
        await InvokeAsync(StateHasChanged);
        try
        {
            if (_cart.Items.Count == 0)
            {
                _displayedPrice = null;
                _quote = null;
                _quoteError = null;
                _priceNotice = null;
                _lastQuoteWasPreview = false;
                return;
            }
            if (_hasInvalidGroups)
            {
                _quote = null;
                _quoteError = "Produkty z jednego punktu odbioru muszą mieć wspólny termin. Popraw koszyk.";
                return;
            }

            // A failed request says nothing about promo validity. Keep all choices until
            // the customer explicitly removes a particular code for a particular shop.
            var quote = await Api.GetPaymentQuoteAsync(BuildPaymentQuoteRequest());
            if (version != _quoteVersion)
                return;
            var price = CheckoutPrice.From(quote);
            if (price.Items.Count != _cart.Items.Count ||
                !_cart.Items.All(item => price.Items.ContainsKey(item.ProductId)) ||
                !price.Tenants.Keys.ToHashSet().SetEquals(_cart.Items.Select(i => i.TenantId)) ||
                !quote.Tenants.All(t => t.AppliedDiscountCode == GetAppliedDiscount(t.TenantId) &&
                                        t.AppliedVoucherCode == GetAppliedVoucher(t.TenantId)))
            {
                _quote = null;
                _quoteError = "Nie udało się potwierdzić wszystkich pozycji i kodów. Odśwież wycenę.";
                return;
            }

            if (customerEdit)
                _priceNotice = null;
            else if (_displayedPrice is not null && !price.Matches(_displayedPrice))
                _priceNotice = CheckoutPriceChanged.Message;

            ReconcileAcceptedRentalTerms(quote);
            _displayedPrice = price;
            _lastQuoteWasPreview = quote.IsPreview;
            _quote = quote;
            _quoteError = null;
        }
        catch (Exception ex)
        {
            if (version != _quoteVersion)
                return;
            _quote = null;
            _quoteError = "Nie udało się potwierdzić wyceny. Spróbuj ponownie.";
            Console.Error.WriteLine($"Checkout quote failed: {ex.GetType().Name}");
        }
        finally
        {
            if (version == _quoteVersion)
            {
                _readingQuote = false;
                await InvokeAsync(StateHasChanged);
            }
        }
    }

    private PaymentQuoteRequest BuildPaymentQuoteRequest()
    {
        if (CartGroups.Count == 0)
            return new PaymentQuoteRequest();

        var first = CartGroups[0].Items[0];
        return new PaymentQuoteRequest
        {
            // Pola top-level pozostają dla zgodności ze starszym API. Backend v2
            // korzysta z RentalGroups i terminów właściwych dla wypożyczalni.
            StartDateUtc = PolishRentalTime.ToUtc(first.StartDate),
            EndDateUtc = PolishRentalTime.ToUtc(first.EndDate),
            RentalType = first.RentalType,
            HoursRented = first.HoursRented,
            Items = new List<CreateRentalItem>(),
            RentalGroups = CartGroups.Select(group =>
            {
                var terms = group.Items[0];
                return new RentalGroupQuoteRequest
                {
                    TenantId = group.TenantId,
                    StartDateUtc = PolishRentalTime.ToUtc(terms.StartDate),
                    EndDateUtc = PolishRentalTime.ToUtc(terms.EndDate),
                    RentalType = terms.RentalType,
                    HoursRented = terms.HoursRented,
                    DiscountCode = GetAppliedDiscount(group.TenantId),
                    VoucherCode = GetAppliedVoucher(group.TenantId),
                    Items = group.Items.Select(item => new CreateRentalItem
                    {
                        ProductId = item.ProductId,
                        Quantity = item.Quantity
                    }).ToList()
                };
            }).ToList()
        };
    }

    private void ReconcileAcceptedRentalTerms(PaymentQuoteResponse quote)
    {
        var current = quote.Tenants.ToDictionary(
            tenant => tenant.TenantId,
            tenant => tenant.RentalTerms.ContentHash);
        foreach (var accepted in _acceptedRentalTermHashes.ToList())
        {
            if (!current.TryGetValue(accepted.Key, out var currentHash) ||
                !string.Equals(accepted.Value, currentHash, StringComparison.OrdinalIgnoreCase))
            {
                _acceptedRentalTermHashes.Remove(accepted.Key);
            }
        }
    }

    private bool IsTenantTermsAccepted(TenantQuoteBreakdown tenant) =>
        _acceptedRentalTermHashes.TryGetValue(tenant.TenantId, out var acceptedHash) &&
        string.Equals(
            acceptedHash,
            tenant.RentalTerms.ContentHash,
            StringComparison.OrdinalIgnoreCase);

    private void OnTenantTermsAcceptanceChanged(
        TenantQuoteBreakdown tenant,
        ChangeEventArgs args)
    {
        var accepted = args.Value is bool boolValue
            ? boolValue
            : bool.TryParse(args.Value?.ToString(), out var parsed) && parsed;
        if (accepted)
            _acceptedRentalTermHashes[tenant.TenantId] = tenant.RentalTerms.ContentHash;
        else
            _acceptedRentalTermHashes.Remove(tenant.TenantId);
    }

    private string GetDiscountInput(Guid tenantId) =>
        _discountInputs.TryGetValue(tenantId, out var val) ? val : string.Empty;

    private void SetDiscountInput(Guid tenantId, string? val) =>
        _discountInputs[tenantId] = val ?? string.Empty;

    private string GetVoucherInput(Guid tenantId) =>
        _voucherInputs.TryGetValue(tenantId, out var val) ? val : string.Empty;

    private void SetVoucherInput(Guid tenantId, string? val) =>
        _voucherInputs[tenantId] = val ?? string.Empty;

    private string? GetAppliedDiscount(Guid tenantId) =>
        _appliedDiscounts.TryGetValue(tenantId, out var code) && !string.IsNullOrWhiteSpace(code) ? code : null;

    private string? GetAppliedVoucher(Guid tenantId) =>
        _appliedVouchers.TryGetValue(tenantId, out var code) && !string.IsNullOrWhiteSpace(code) ? code : null;

    private string? GetPromoFeedback(Guid tenantId) =>
        _promoFeedback.TryGetValue(tenantId, out var msg) ? msg : null;

    private bool IsPromoPanelOpen(TenantQuoteBreakdown tenant) =>
        !string.IsNullOrWhiteSpace(tenant.AppliedDiscountCode) ||
        !string.IsNullOrWhiteSpace(tenant.AppliedVoucherCode) ||
        !string.IsNullOrWhiteSpace(GetPromoFeedback(tenant.TenantId));

    private async Task ApplyDiscountAsync(TenantQuoteBreakdown tenant)
    {
        if (CheckoutBusy)
            return;
        var code = GetDiscountInput(tenant.TenantId).Trim().ToUpperInvariant();
        if (string.IsNullOrWhiteSpace(code))
        {
            _promoFeedback[tenant.TenantId] = "Wpisz kod rabatowy.";
            return;
        }

        _checkingPromotion = true;
        try
        {
            var orderBase = tenant.SubtotalBeforeDiscounts > 0m ? tenant.SubtotalBeforeDiscounts : tenant.TotalAmount;
            var result = await Api.ValidateDiscountCodeAsync(new DiscountValidateRequest(tenant.TenantId, code, orderBase));
            if (_disposed || !_cart.Items.Any(i => i.TenantId == tenant.TenantId))
                return;
            if (!result.IsValid)
            {
                _promoFeedback[tenant.TenantId] = result.Reason ?? "Kod rabatowy jest nieprawidłowy.";
                Snackbar.Add(_promoFeedback[tenant.TenantId]!, Severity.Warning);
                return;
            }

            _appliedDiscounts[tenant.TenantId] = code;
            _promoFeedback[tenant.TenantId] = null;
            await ReadQuoteAsync(customerEdit: true);
            if (!_disposed && _quote is not null)
                Snackbar.Add($"Zastosowano kod rabatowy {code}.", Severity.Success);
        }
        catch (Exception ex)
        {
            _promoFeedback[tenant.TenantId] = "Nie udało się zweryfikować kodu rabatowego.";
            Console.Error.WriteLine($"Discount validate failed: {ex.GetType().Name}");
        }
        finally
        {
            _checkingPromotion = false;
        }
    }

    private async Task RemoveDiscountAsync(Guid tenantId)
    {
        if (CheckoutBusy)
            return;
        _appliedDiscounts.Remove(tenantId);
        _promoFeedback[tenantId] = null;
        await ReadQuoteAsync(customerEdit: true);
    }

    private async Task ApplyVoucherAsync(TenantQuoteBreakdown tenant)
    {
        if (CheckoutBusy)
            return;
        var code = GetVoucherInput(tenant.TenantId).Trim().ToUpperInvariant();
        if (string.IsNullOrWhiteSpace(code))
        {
            _promoFeedback[tenant.TenantId] = "Wpisz kod vouchera.";
            return;
        }

        if (tenant.TotalAmount <= 0m)
        {
            _promoFeedback[tenant.TenantId] = "Cena wynajmu wynosi już 0,00 zł — voucher nie jest potrzebny.";
            return;
        }

        _checkingPromotion = true;
        try
        {
            var result = await Api.ValidateVoucherAsync(new VoucherValidateRequest(code, tenant.TenantId));
            if (_disposed || !_cart.Items.Any(i => i.TenantId == tenant.TenantId))
                return;
            if (!result.IsValid)
            {
                _promoFeedback[tenant.TenantId] = result.Reason ?? "Voucher jest nieprawidłowy.";
                Snackbar.Add(_promoFeedback[tenant.TenantId]!, Severity.Warning);
                return;
            }

            _appliedVouchers[tenant.TenantId] = code;
            _promoFeedback[tenant.TenantId] = null;
            await ReadQuoteAsync(customerEdit: true);
            if (!_disposed && _quote is not null)
                Snackbar.Add("Zastosowano voucher.", Severity.Success);
        }
        catch (Exception ex)
        {
            _promoFeedback[tenant.TenantId] = "Nie udało się zweryfikować vouchera.";
            Console.Error.WriteLine($"Voucher validate failed: {ex.GetType().Name}");
        }
        finally
        {
            _checkingPromotion = false;
        }
    }

    private async Task RemoveVoucherAsync(Guid tenantId)
    {
        if (CheckoutBusy)
            return;
        _appliedVouchers.Remove(tenantId);
        _promoFeedback[tenantId] = null;
        await ReadQuoteAsync(customerEdit: true);
    }
}
