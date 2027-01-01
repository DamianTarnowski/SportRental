using SportRental.Shared.Models;
using SportRental.Shared.Time;

namespace SportRental.Shared.Services;

public interface ICartService
{
    event EventHandler? CartChanged;
    Cart GetCart();
    Task EnsureLoadedAsync() => Task.CompletedTask;
    IReadOnlyCollection<Guid> LastUnavailableProductIds { get; }
    string? LastHoldError { get; }
    Task<CartUpdateResult> AddToCartAsync(ProductDto product, int quantity = 1, DateTime? startDate = null, DateTime? endDate = null);
    Task<CartUpdateResult> AddHourlyToCartAsync(ProductDto product, RentalPeriod period, int quantity = 1);
    Task<CartUpdateResult> RemoveFromCartAsync(Guid productId);
    Task<CartUpdateResult> AdjustQuantityAsync(Guid productId, int delta);
    Task<CartUpdateResult> UpdateQuantityAsync(Guid productId, int quantity);
    Task<CartUpdateResult> UpdateDatesAsync(Guid productId, DateTime startDate, DateTime endDate);
    Task<CartUpdateResult> UpdateRentalTypeAsync(Guid productId, RentalTypeDto rentalType, int? hoursRented);
    Task<CartUpdateResult> UpdateTenantRentalTermsAsync(
        Guid tenantId,
        DateTime startDate,
        DateTime endDate,
        RentalTypeDto rentalType,
        int? hoursRented);
    Task<CartUpdateResult> ClearCartAsync();
    Task<CartUpdateResult> CompleteCheckoutAsync(Guid cartReference);
    /// <summary>Usuwa sprzęt, za który klient zapłacił, ale zamknął stronę potwierdzenia, zanim zdążyła opróżnić koszyk.</summary>
    Task SettlePaidAsync() => Task.CompletedTask;
    Task<CartAvailability> CheckAvailabilityAsync();
    Task<bool> ValidateAvailabilityAsync();
    Task<string> GetHoldSessionIdAsync();

    // Holds lifecycle
    Task<bool> EnsureHoldsAsync();
    Task RefreshHoldsIfNeededAsync(TimeSpan? beforeExpiry = null);
    Task<CartUpdateResult> UpdateHoldExpirationsAsync(IReadOnlyCollection<Guid> holdIds, DateTime expiresAtUtc, Guid? cartReference = null);
    Task<CartUpdateResult> ReleaseHoldAsync(Guid productId);
    Task<CartUpdateResult> ReleaseAllHoldsAsync();
}
