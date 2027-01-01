using SportRental.Shared.Models;
using SportRental.Shared.Legal;
using SportRental.Shared.Time;

namespace SportRental.Shared.Services;

public interface IApiService
{
    string? LastHoldError { get; }

    // Konfiguracja API
    void SetBaseUrl(string baseUrl);
    void SetTenantId(Guid? tenantId);

    // Dokumenty prawne i publiczne dane operatora platformy
    Task<LegalInfoDto> GetLegalInfoAsync();

    // Lokalizacje wypożyczalni
    Task<List<TenantLocationDto>> GetTenantLocationsAsync(Guid? tenantId = null);
    Task<CatalogMapResponse> GetCatalogMapAsync(ProductFilterRequest filter, CancellationToken ct = default);

    // Kontakt z wybraną wypożyczalnią
    Task SendContactMessageAsync(ContactMessageRequest request);

    // Produkty
    Task<List<ProductDto>> GetProductsAsync(int page = 1, int pageSize = 50);
    Task<ProductsPagedResponse> GetProductsPagedAsync(ProductFilterRequest filter);
    Task<ProductCatalogFacetsDto> GetProductCatalogFacetsAsync();
    Task<ProductDto?> GetProductAsync(Guid id);
    /// <summary>Najbliższy termin, w którym wypożyczalnia tego sprzętu jest otwarta przy odbiorze i zwrocie.</summary>
    Task<RentalPeriod?> GetFirstPeriodAsync(Guid productId, CancellationToken ct = default);
    Task<CartProduct[]> GetCartProductsAsync(Guid[] productIds);
    Task<ProductDto?> GetProductForPeriodAsync(Guid id, RentalPeriod period, RentalTypeDto tariff, CancellationToken ct = default);

    // Klienci
    Task<CustomerDto?> UpdateCustomerAsync(Guid id, CreateCustomerRequest request);
    Task<CustomerDto?> FindCustomerByEmailAsync(string email);
    Task<CustomerDto?> GetCustomerAsync(Guid id);

    // Platnosci
    Task<PaymentQuoteResponse> GetPaymentQuoteAsync(PaymentQuoteRequest request);
    Task<DiscountValidateResponse> ValidateDiscountCodeAsync(DiscountValidateRequest request);
    Task<VoucherValidateResponse> ValidateVoucherAsync(VoucherValidateRequest request);
    Task<CheckoutStartResult> CreateCheckoutSessionAsync(CreateCheckoutSessionRequest request);
    Task<FinalizeSessionResponse?> FinalizeCheckoutSessionAsync(string sessionId);
    /// <summary>False także wtedy, gdy nie udało się tego sprawdzić.</summary>
    Task<bool> IsCheckoutPaidAsync(Guid cartReference);

    // Wynajmy
    Task<RentalResponse> CreateRentalAsync(CreateRentalRequest request);
    Task<bool> CancelRentalAsync(Guid rentalId);
    Task<BookingCancellation> RequestCancellationAsync(Guid rentalId);
    Task<string?> GetContractUrlAsync(Guid rentalId);
    Task<List<MyRentalDto>> GetMyRentalsAsync(string? status = null, DateTime? from = null, DateTime? to = null, Guid? customerId = null);

    Task<RentalHistoryPage> GetRentalHistoryAsync(RentalHistoryRequest request, CancellationToken ct = default);
    Task<List<MyRentalDto>> GetRentalSelectionAsync(Guid[] ids, Guid? orderId = null, CancellationToken ct = default);

    // Holds (tymczasowe rezerwacje)
    Task<CreateHoldResponse?> CreateHoldAsync(CreateHoldRequest request);
    Task<RebookingResult> RebookHoldsAsync(RebookHoldsRequest request);
    Task<CreateHoldResponse?> RefreshHoldAsync(Guid holdId, string sessionId, int ttlMinutes = 10);
    Task<bool> DeleteHoldAsync(Guid holdId, string? sessionId = null);

    // Guest session (bez rejestracji konta)
    Task<GuestSessionResult?> CreateGuestSessionAsync(GuestSessionPayload payload);
    Task<bool> RequestGuestOrderAccessAsync(GuestOrderAccessRequest request);
    Task<GuestSessionResult?> RedeemGuestOrderAccessAsync(string token);

    // Opinie
    Task<RentalReviewDto?> PostRentalReviewAsync(CreateRentalReviewRequest request);
    Task<List<RentalReviewDto>> GetTenantReviewsAsync(Guid tenantId, int page = 1, int pageSize = 20);
    Task<ReviewSummaryDto> GetTenantReviewSummaryAsync(Guid tenantId);
    Task<List<RentalReviewDto>> GetReviewsAsync(int page = 1, int pageSize = 20);
    Task<ReviewSummaryDto> GetReviewSummaryAsync();
}

public sealed class GuestSessionPayload
{
    public required string FullName { get; init; }
    public required string Email { get; init; }
    public string? PhoneNumber { get; init; }
    public string? Address { get; init; }
    public string? DocumentNumber { get; init; }
    public string? CompanyName { get; init; }
    public string? Nip { get; init; }
    public string? Notes { get; init; }
}

// SEC-009: access token trafia do HttpOnly cookie po stronie serwera,
// więc WASM go nie widzi i nie potrzebuje w tej odpowiedzi.
public sealed class GuestSessionResult
{
    public required int ExpiresIn { get; init; }
    public required Guid CustomerId { get; init; }
    public required string Email { get; init; }
    public required string FullName { get; init; }
}

public sealed class GuestOrderAccessRequest
{
    public required string Email { get; init; }
    public required string OrderNumber { get; init; }
}
