namespace SportRental.Shared.Models;

/// <summary>Towar na sprzedaż widoczny dla klienta. Ceny są brutto w PLN.</summary>
public sealed record SaleProductDto
{
    public Guid Id { get; init; }
    public Guid TenantId { get; init; }
    public string TenantName { get; init; } = string.Empty;
    public string? City { get; init; }
    public string Name { get; init; } = string.Empty;
    public string? Category { get; init; }
    public string? Producer { get; init; }
    public string? Description { get; init; }
    public string? ImageUrl { get; init; }
    public string? ImageBasePath { get; init; }
    public int[]? ImageVariantWidths { get; init; }
    public decimal Price { get; init; }
    public int Available { get; init; }

    /// <summary>Cena wysyłki całego zamówienia w tej wypożyczalni. Null oznacza tylko odbiór na miejscu.</summary>
    public decimal? ShippingPrice { get; init; }
}

public sealed record SaleProductPage(IReadOnlyList<SaleProductDto> Items, int Total);

/// <summary>Towary z jednej wypożyczalni w płatności online. Ceny są ostatnio pokazanymi klientowi, serwer liczy własne.</summary>
public sealed record CheckoutSaleRequest(Guid TenantId, IReadOnlyList<CheckoutSaleItem> Items, CheckoutShipping? Shipping = null);
public sealed record CheckoutSaleItem(Guid ProductId, int Quantity, decimal ExpectedPrice);

/// <summary>Brak wysyłki oznacza odbiór w wypożyczalni.</summary>
public sealed record CheckoutShipping(ShippingAddress Address, decimal ExpectedPrice);

public sealed record ShippingAddress(string Street, string PostalCode, string City)
{
    public ShippingAddress Normalized()
    {
        var digits = string.Concat((PostalCode ?? string.Empty).Where(char.IsAsciiDigit));
        return new((Street ?? string.Empty).Trim(),
            digits.Length == 5 ? $"{digits[..2]}-{digits[2..]}" : (PostalCode ?? string.Empty).Trim(),
            (City ?? string.Empty).Trim());
    }

    /// <summary>Czego brakuje w adresie. Null oznacza adres gotowy do nadania paczki.</summary>
    public string? Problem()
    {
        var (street, code, city) = Normalized();
        if (street.Length is < 3 or > 200)
            return "Podaj ulicę i numer domu do wysyłki.";
        if (code.Length != 6 || code[2] != '-' || !code.Remove(2, 1).All(char.IsAsciiDigit))
            return "Podaj kod pocztowy w formacie 00-000.";
        return city.Length is < 2 or > 100 ? "Podaj miejscowość do wysyłki." : null;
    }
}

/// <summary>
/// Zakup samych towarów. <paramref name="PurchaseId"/> powstaje w koszyku i zmienia się razem z jego zawartością,
/// więc podwójne kliknięcie wraca do tej samej płatności, a nowy zakup dostaje nową.
/// </summary>
public sealed record CreateGoodsCheckoutRequest(
    Guid PurchaseId,
    IReadOnlyList<CheckoutSaleRequest> Sales,
    string? AcceptedTermsVersion,
    string? AcknowledgedPrivacyVersion,
    CheckoutBilling? Billing = null);

public enum PurchaseStatus
{
    Paid,
    Ready,
    Shipped,
    Completed,
    Cancelled,
    Refunded
}

/// <summary>Zamówienie towarów w „Moich wynajmach”.</summary>
public sealed record PurchaseDto
{
    public Guid Id { get; init; }
    public string Number { get; init; } = string.Empty;
    public Guid TenantId { get; init; }
    public string ShopName { get; init; } = string.Empty;
    public string? ShopAddress { get; init; }
    public string? ShopPhone { get; init; }
    public string? ShopEmail { get; init; }
    public Guid? RentalId { get; init; }
    public Guid? CheckoutReference { get; init; }
    public PurchaseStatus Status { get; init; }
    public bool Shipping { get; init; }
    public ShippingAddress? Address { get; init; }
    public string? Carrier { get; init; }
    public string? TrackingNumber { get; init; }
    public decimal ItemsAmount { get; init; }
    public decimal ShippingAmount { get; init; }
    public decimal TotalAmount { get; init; }
    public string? ClosedReason { get; init; }
    public DateTime CreatedAtUtc { get; init; }
    public IReadOnlyList<PurchaseLineDto> Lines { get; init; } = [];
}

public sealed record PurchaseLineDto(Guid ProductId, string Name, int Quantity, decimal UnitPrice, decimal Subtotal);
