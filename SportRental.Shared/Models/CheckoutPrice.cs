namespace SportRental.Shared.Models;

/// <summary>Amounts displayed to the customer in PLN. A deposit is separate from the rental price.</summary>
public sealed record CheckoutAmounts(
    decimal SubtotalBeforeDiscounts,
    decimal DiscountAmount,
    decimal TotalAmount,
    decimal VoucherAmount,
    decimal AmountDueAtPickup,
    decimal DepositAmount);

/// <summary>
/// A comparison against the last displayed quote. Only the server calculation funds the payment.
/// Compare each shop and line separately since opposite price changes can cancel out in the total.
/// </summary>
public sealed class CheckoutPrice
{
    public required CheckoutAmounts Summary { get; init; }
    public required Dictionary<Guid, CheckoutAmounts> Tenants { get; init; }
    public required Dictionary<Guid, decimal> Items { get; init; }

    public static CheckoutPrice From(PaymentQuoteResponse quote) => new()
    {
        Summary = new(quote.SubtotalBeforeDiscounts, quote.DiscountAmount, quote.TotalAmount,
            quote.VoucherAmount, quote.AmountDueAtPickup, quote.DepositAmount),
        Tenants = quote.Tenants.ToDictionary(t => t.TenantId, t => new CheckoutAmounts(
            t.SubtotalBeforeDiscounts, t.DiscountAmount, t.TotalAmount,
            t.VoucherAmount, t.AmountDueAtPickup, t.DepositAmount)),
        Items = quote.Items.ToDictionary(i => i.ProductId, i => i.Subtotal)
    };

    public bool Matches(CheckoutPrice? other) =>
        other is { Summary: not null, Items: not null, Tenants: not null } &&
        other.Summary == Summary &&
        other.Tenants.Count == Tenants.Count &&
        other.Items.Count == Items.Count &&
        Tenants.All(pair => other.Tenants.TryGetValue(pair.Key, out var value) && pair.Value == value) &&
        Items.All(pair => other.Items.TryGetValue(pair.Key, out var value) && pair.Value == value);
}

public sealed record CheckoutPriceChanged
{
    public const string Code = "checkout.quote_changed";
    public const string Message = "Wycena się zmieniła. Sprawdź aktualne kwoty przed płatnością.";
}

/// <summary>Ten koszyk towarów jest już opłacony. To samo można kupić jeszcze raz, ale jako nowy zakup i po nowym potwierdzeniu.</summary>
public sealed record PurchaseSettled
{
    public const string Code = "checkout.purchase_settled";
    public const string Message = "Płatność za te towary jest już rozliczona. Sprawdź ją w historii. Jeśli chcesz kupić je jeszcze raz, potwierdź zakup ponownie.";
}

public union CheckoutStartResult(CheckoutSessionResponse, CheckoutPriceChanged, PurchaseSettled, ReservationRefused);
