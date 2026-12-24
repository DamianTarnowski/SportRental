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
    Task AddToCartAsync(ProductDto product, int quantity = 1, DateTime? startDate = null, DateTime? endDate = null);
    Task AddHourlyToCartAsync(ProductDto product, RentalPeriod period, int quantity = 1);
    Task RemoveFromCartAsync(Guid productId);
    Task UpdateQuantityAsync(Guid productId, int quantity);
    Task UpdateDatesAsync(Guid productId, DateTime startDate, DateTime endDate);
    Task UpdateRentalTypeAsync(Guid productId, RentalTypeDto rentalType, int? hoursRented);
    Task UpdateTenantRentalTermsAsync(
        Guid tenantId,
        DateTime startDate,
        DateTime endDate,
        RentalTypeDto rentalType,
        int? hoursRented);
    Task ClearCartAsync();
    Task<bool> ValidateAvailabilityAsync();
    Task<string> GetHoldSessionIdAsync();

    // Holds lifecycle
    Task<bool> EnsureHoldsAsync();
    Task RefreshHoldsIfNeededAsync(TimeSpan? beforeExpiry = null);
    Task UpdateHoldExpirationsAsync(IReadOnlyCollection<Guid> holdIds, DateTime expiresAtUtc);
    Task ReleaseHoldAsync(Guid productId);
    Task ReleaseAllHoldsAsync();
}
