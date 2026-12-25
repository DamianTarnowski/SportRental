namespace SportRental.Shared.Models;

public static class CheckoutLimits
{
    public const int Products = 50;
    public const int Shops = 10;
    public static string TooManyProducts => $"Jedno zamówienie może zawierać maksymalnie {Products} produktów.";
    public static string TooManyShops => $"Jedno zamówienie może obejmować maksymalnie {Shops} wypożyczalni.";
}

/// <summary>Listing metadata for a cart, without images, descriptions or prices for other dates.</summary>
public sealed record CartProduct(
    Guid Id, Guid TenantId, bool IsAvailable, int AvailableQuantity, bool HasHourlyRate,
    string? TenantName, string? PickupAddress, string? City);

public sealed record CartReady;
public sealed record UnavailableProducts(Guid[] ProductIds);
public union CartAvailability(CartReady, UnavailableProducts, ReservationRefused);
