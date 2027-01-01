using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using SportRental.Shared.Legal;
using SportRental.Shared.Models;
using SportRental.Shared.Time;

namespace SportRental.Shared.Services;

public class ApiService : IApiService
{
    public string? LastHoldError { get; private set; }
    private readonly HttpClient _httpClient;
    private string _baseUrl = string.Empty;
    private Guid? _tenantId;
    private static readonly JsonSerializerOptions _jsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    public ApiService(HttpClient httpClient)
    {
        _httpClient = httpClient;
    }

    public void SetBaseUrl(string baseUrl)
    {
        _baseUrl = baseUrl.TrimEnd('/');
        // NIE ustawiamy BaseAddress - używamy pełnych URL w metodach
        // HttpClient.BaseAddress można ustawić tylko raz, więc lepiej tego unikać
    }

    public void SetTenantId(Guid? tenantId)
    {
        _tenantId = tenantId;
        _httpClient.DefaultRequestHeaders.Remove("X-Tenant-Id");
        if (tenantId.HasValue)
        {
            _httpClient.DefaultRequestHeaders.Add("X-Tenant-Id", tenantId.Value.ToString());
        }
    }

    public async Task<List<TenantLocationDto>> GetTenantLocationsAsync(Guid? tenantId = null)
    {
        var url = $"{_baseUrl}/api/tenants/locations";
        if (tenantId is { } id)
            url += $"?tenantId={id:D}";
        return await _httpClient.GetFromJsonAsync<List<TenantLocationDto>>(url, _jsonOptions)
            ?? new List<TenantLocationDto>();
    }

    public async Task<CatalogMapResponse> GetCatalogMapAsync(ProductFilterRequest filter, CancellationToken ct = default)
    {
        var query = filter.ToMapQueryString();
        var url = $"{_baseUrl}/api/products/locations";
        if (query.Length > 0) url += $"?{query}";
        return await _httpClient.GetFromJsonAsync<CatalogMapResponse>(url, _jsonOptions, ct)
            ?? throw new JsonException("Brak wyników mapy w odpowiedzi serwera.");
    }

    public async Task<LegalInfoDto> GetLegalInfoAsync()
    {
        return await _httpClient.GetFromJsonAsync<LegalInfoDto>(
                   $"{_baseUrl}/api/legal/info",
                   _jsonOptions)
               ?? new LegalInfoDto();
    }

    public async Task SendContactMessageAsync(ContactMessageRequest request)
    {
        var response = await _httpClient.PostAsJsonAsync($"{_baseUrl}/api/contact", request);
        await EnsureApiSuccessAsync(response);
    }

    public async Task<List<ProductDto>> GetProductsAsync(int page = 1, int pageSize = 50)
    {
        var url = $"{_baseUrl}/api/products?page={page}&pageSize={pageSize}";
        var response = await _httpClient.GetFromJsonAsync<ProductsPagedResponse>(url, _jsonOptions);
        return response?.Items ?? new List<ProductDto>();
    }

    public async Task<ProductsPagedResponse> GetProductsPagedAsync(ProductFilterRequest filter)
    {
        var url = $"{_baseUrl}/api/products?{filter.ToQueryString()}";
        var response = await _httpClient.GetFromJsonAsync<ProductsPagedResponse>(url, _jsonOptions);
        return response ?? new ProductsPagedResponse();
    }

    public async Task<ProductCatalogFacetsDto> GetProductCatalogFacetsAsync()
    {
        return await _httpClient.GetFromJsonAsync<ProductCatalogFacetsDto>(
                   $"{_baseUrl}/api/products/facets",
                   _jsonOptions)
               ?? new ProductCatalogFacetsDto();
    }

    public async Task<CartProduct[]> GetCartProductsAsync(Guid[] productIds)
    {
        if (productIds.Length == 0)
            return [];

        List<CartProduct> products = [];
        // Legacy local carts can exceed the current order limit.
        foreach (var part in productIds.Distinct().Chunk(CheckoutLimits.Products))
        {
            var ids = string.Join(',', part.Select(id => id.ToString("N")));
            var batch = await _httpClient.GetFromJsonAsync<CartProduct[]>(
                $"{_baseUrl}/api/products/lookup?ids={ids}", _jsonOptions);
            products.AddRange(batch ?? throw new JsonException("Missing cart product data."));
        }
        return [.. products];
    }

    public Task<ProductDto?> GetProductAsync(Guid id) =>
        ReadProductAsync($"{_baseUrl}/api/products/{id}", CancellationToken.None);

    public Task<ProductDto?> GetProductForPeriodAsync(
        Guid id, RentalPeriod period, RentalTypeDto tariff, CancellationToken ct = default) =>
        ReadProductAsync($"{_baseUrl}/api/products/{id}?{period.ToQueryString()}&alternatives=true" +
            (tariff == RentalTypeDto.Hourly ? "&hourly=true" : ""), ct);

    public async Task<RentalPeriod?> GetFirstPeriodAsync(Guid productId, CancellationToken ct = default)
    {
        try
        {
            using var response = await _httpClient.GetAsync($"{_baseUrl}/api/products/{productId}/first-period", ct);
            return response.StatusCode == HttpStatusCode.OK && await response.Content.ReadFromJsonAsync<FirstPeriodDto>(_jsonOptions, ct) is { } first
                && RentalPeriod.FromLocal(RentalPeriod.Parse(first.Pickup), RentalPeriod.Parse(first.ReturnAt)) is RentalPeriod period ? period : null;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            // To tylko podpowiedź. Bez niej klient zaczyna od zwykłego terminu i sam go zmienia.
            return null;
        }
    }

    private async Task<ProductDto?> ReadProductAsync(string url, CancellationToken ct)
    {
        using var response = await _httpClient.GetAsync(url, ct);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return null;
        await EnsureApiSuccessAsync(response);
        return await response.Content.ReadFromJsonAsync<ProductDto>(_jsonOptions, ct);
    }

    public async Task<CustomerDto?> UpdateCustomerAsync(Guid id, CreateCustomerRequest request)
    {
        var response = await _httpClient.PutAsJsonAsync($"{_baseUrl}/api/customers/{id}", request);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        await EnsureApiSuccessAsync(response);
        return await response.Content.ReadFromJsonAsync<CustomerDto>()
            ?? throw new InvalidOperationException("Failed to update customer");
    }

    public async Task<CustomerDto?> FindCustomerByEmailAsync(string email)
    {
        if (string.IsNullOrWhiteSpace(email))
        {
            return null;
        }

        try
        {
            var response = await _httpClient.GetAsync($"{_baseUrl}/api/customers/by-email?email={Uri.EscapeDataString(email)}");
            // 401 = anonimowy wywołujący; 404 = brak/nieuprawniony. Zwracamy null, nie lookuje cudzych.
            if (response.StatusCode == HttpStatusCode.NotFound || response.StatusCode == HttpStatusCode.Unauthorized)
            {
                return null;
            }

            await EnsureApiSuccessAsync(response);
            return await response.Content.ReadFromJsonAsync<CustomerDto>();
        }
        catch (Exception)
        {
            return null;
        }
    }

    public async Task<CustomerDto?> GetCustomerAsync(Guid id)
    {
        var response = await _httpClient.GetAsync($"{_baseUrl}/api/customers/{id}");
        if (response.StatusCode == HttpStatusCode.NotFound)
            return null;
        await EnsureApiSuccessAsync(response);
        return await response.Content.ReadFromJsonAsync<CustomerDto>(_jsonOptions);
    }

    public async Task<PaymentQuoteResponse> GetPaymentQuoteAsync(PaymentQuoteRequest request)
    {
        var response = await _httpClient.PostAsJsonAsync($"{_baseUrl}/api/payments/quote", request);
        await EnsureApiSuccessAsync(response);
        return await response.Content.ReadFromJsonAsync<PaymentQuoteResponse>()
            ?? throw new InvalidOperationException("Failed to retrieve payment quote");
    }

    public async Task<DiscountValidateResponse> ValidateDiscountCodeAsync(DiscountValidateRequest request)
    {
        var response = await _httpClient.PostAsJsonAsync($"{_baseUrl}/api/discount-codes/validate", request);
        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync();
            return new DiscountValidateResponse(false, 0m, ReadSafeError(body) ?? "Nie udało się zweryfikować kodu rabatowego.");
        }

        return await response.Content.ReadFromJsonAsync<DiscountValidateResponse>(_jsonOptions)
            ?? new DiscountValidateResponse(false, 0m, "Nieprawidłowa odpowiedź serwera.");
    }

    public async Task<VoucherValidateResponse> ValidateVoucherAsync(VoucherValidateRequest request)
    {
        var response = await _httpClient.PostAsJsonAsync($"{_baseUrl}/api/vouchers/validate", request);
        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync();
            return new VoucherValidateResponse(false, 0m, ReadSafeError(body) ?? "Nie udało się zweryfikować vouchera.");
        }

        return await response.Content.ReadFromJsonAsync<VoucherValidateResponse>(_jsonOptions)
            ?? new VoucherValidateResponse(false, 0m, "Nieprawidłowa odpowiedź serwera.");
    }

    public async Task<CheckoutStartResult> CreateCheckoutSessionAsync(CreateCheckoutSessionRequest request)
    {
        using var response = await _httpClient.PostAsJsonAsync($"{_baseUrl}/api/checkout/create-session", request);
        if (response.StatusCode == HttpStatusCode.Conflict)
        {
            var refusal = await response.Content.ReadFromJsonAsync<CheckoutConflict>();
            if (refusal?.Code == CheckoutPriceChanged.Code)
                return new CheckoutPriceChanged();
            if (refusal?.Code == PurchaseSettled.Code)
                return new PurchaseSettled();

            return new ReservationRefused(refusal?.Error is { Length: > 0 and <= 300 } reason
                ? reason : "Rezerwacja się zmieniła. Sprawdź koszyk przed płatnością.");
        }

        await EnsureApiSuccessAsync(response);
        return await response.Content.ReadFromJsonAsync<CheckoutSessionResponse>()
            ?? throw new InvalidOperationException("Failed to create checkout session");
    }

    private sealed record CheckoutConflict(string? Code, string? Error);

    public async Task<FinalizeSessionResponse?> FinalizeCheckoutSessionAsync(string sessionId)
    {
        try
        {
            var response = await _httpClient.PostAsync($"{_baseUrl}/api/checkout/finalize-session/{sessionId}", null);
            var result = await response.Content.ReadFromJsonAsync<FinalizeSessionResponse>(_jsonOptions);
            if (result is not null)
                return result;
            await EnsureApiSuccessAsync(response);
            return null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    public async Task<bool> IsCheckoutPaidAsync(Guid cartReference)
    {
        try
        {
            return await _httpClient.GetFromJsonAsync<bool>($"{_baseUrl}/api/checkout/paid/{cartReference}");
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or IOException)
        {
            return false;
        }
    }

    public async Task<RentalResponse> CreateRentalAsync(CreateRentalRequest request)
    {
        var response = await _httpClient.PostAsJsonAsync($"{_baseUrl}/api/rentals", request);
        await EnsureApiSuccessAsync(response);
        return await response.Content.ReadFromJsonAsync<RentalResponse>()
            ?? throw new InvalidOperationException("Failed to create rental");
    }

    public async Task<bool> CancelRentalAsync(Guid rentalId)
    {
        using var response = await _httpClient.DeleteAsync($"{_baseUrl}/api/rentals/{rentalId}");
        await EnsureApiSuccessAsync(response);
        return true;
    }

    public async Task<BookingCancellation> RequestCancellationAsync(Guid rentalId)
    {
        // Keep the older transport contract for existing integrations, but
        // distinguish a business refusal from an unknown outcome in the UI.
        try
        {
            await CancelRentalAsync(rentalId);
            return new BookingCancelled();
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.Conflict)
        {
            return new ReservationRefused(ex.Message);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException)
        {
            return new CancellationUnconfirmed();
        }
    }

    public async Task<string?> GetContractUrlAsync(Guid rentalId)
    {
        try
        {
            var response = await _httpClient.GetAsync($"{_baseUrl}/api/contracts/{rentalId}");
            if (response.IsSuccessStatusCode)
            {
                return response.Headers.Location?.ToString();
            }

            return null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    public async Task<List<MyRentalDto>> GetMyRentalsAsync(string? status = null, DateTime? from = null, DateTime? to = null, Guid? customerId = null)
    {
        var qp = new List<string>();
        if (!string.IsNullOrWhiteSpace(status)) qp.Add($"status={Uri.EscapeDataString(status)}");
        if (from.HasValue) qp.Add($"from={Uri.EscapeDataString(from.Value.ToString("o"))}");
        if (to.HasValue) qp.Add($"to={Uri.EscapeDataString(to.Value.ToString("o"))}");
        var url = $"{_baseUrl}/api/my-rentals" + (qp.Count > 0 ? "?" + string.Join("&", qp) : string.Empty);
        var list = await _httpClient.GetFromJsonAsync<List<MyRentalDto>>(url, _jsonOptions);
        return list ?? new List<MyRentalDto>();
    }

    public async Task<RentalHistoryPage> GetRentalHistoryAsync(RentalHistoryRequest request, CancellationToken ct = default) =>
        await _httpClient.GetFromJsonAsync<RentalHistoryPage>(
            $"{_baseUrl}/api/my-rentals/history{request.QueryString()}", _jsonOptions, ct)
            ?? throw new JsonException("Missing rental history.");

    public async Task<List<MyRentalDto>> GetRentalSelectionAsync(Guid[] ids, Guid? orderId = null, CancellationToken ct = default)
    {
        var selection = ids.Where(id => id != Guid.Empty).Distinct().ToArray();
        if (orderId == Guid.Empty || selection.Length > CheckoutLimits.Shops ||
            (selection.Length == 0 && orderId is null))
            return [];

        var query = orderId is { } order
            ? $"orderId={order:D}"
            : "ids=" + string.Join(',', selection.Select(id => id.ToString("N")));
        return await _httpClient.GetFromJsonAsync<List<MyRentalDto>>(
            $"{_baseUrl}/api/my-rentals?{query}", _jsonOptions, ct)
            ?? throw new JsonException("Missing rental selection.");
    }

    public async Task<CreateHoldResponse?> CreateHoldAsync(CreateHoldRequest request)
    {
        LastHoldError = null;
        try
        {
            var response = await _httpClient.PostAsJsonAsync($"{_baseUrl}/api/holds", request);
            if (!response.IsSuccessStatusCode)
            {
                var errorBody = await response.Content.ReadAsStringAsync();
                LastHoldError = ReadSafeError(errorBody)
                    ?? "Nie udało się zarezerwować produktu dla wybranego terminu.";
                Console.WriteLine($"CreateHold failed ({response.StatusCode}): {LastHoldError}");
                return null;
            }

            return await response.Content.ReadFromJsonAsync<CreateHoldResponse>();
        }
        catch (Exception ex)
        {
            LastHoldError = "Nie udało się połączyć z serwerem rezerwacji.";
            Console.WriteLine($"CreateHold exception: {ex.GetType().Name}");
            return null;
        }
    }

    private static string? ReadSafeError(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
            return null;

        try
        {
            using var json = System.Text.Json.JsonDocument.Parse(body);
            foreach (var propertyName in new[] { "error", "message" })
            {
                if (json.RootElement.TryGetProperty(propertyName, out var value) &&
                    value.ValueKind == System.Text.Json.JsonValueKind.String)
                {
                    var message = value.GetString()?.Trim();
                    if (!string.IsNullOrWhiteSpace(message) && message.Length <= 300)
                        return message;
                }
            }
        }
        catch (System.Text.Json.JsonException)
        {
            // Nie pokazujemy klientowi surowego HTML ani treści błędu infrastruktury.
        }

        return null;
    }

    public async Task<RebookingResult> RebookHoldsAsync(RebookHoldsRequest request)
    {
        const string failure = "Nie udało się potwierdzić zmiany. Sprawdź rezerwację w koszyku.";
        // A dropped response may follow a successful commit. Retry only an
        // ambiguous transport result, once, with exactly the same operation ID.
        for (var attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                using var response = await _httpClient.PostAsJsonAsync($"{_baseUrl}/api/holds/rebook", request);
                if (!response.IsSuccessStatusCode)
                {
                    if (response.StatusCode is HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable
                        or HttpStatusCode.GatewayTimeout or HttpStatusCode.RequestTimeout)
                        continue;
                    return new ReservationRefused(ReadSafeError(await response.Content.ReadAsStringAsync()) ?? failure);
                }

                var result = await response.Content.ReadFromJsonAsync<RebookedHolds>(_jsonOptions);
                if (result?.Items is null || result.Items.Length != request.Items.Length ||
                    result.Items.Any(i => i is null || i.HoldId == Guid.Empty) ||
                    result.Items.Select(i => i.HoldId).Distinct().Count() != request.Items.Length ||
                    !result.Items.Select(i => i.ProductId).ToHashSet().SetEquals(request.Items.Select(i => i.ProductId)))
                    continue;
                return result;
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or IOException)
            {
                if (attempt == 1)
                    return new ReservationRefused(failure);
            }
        }
        return new ReservationRefused(failure);
    }

    public async Task<bool> DeleteHoldAsync(Guid holdId, string? sessionId = null)
    {
        LastHoldError = null;
        try
        {
            var url = $"{_baseUrl}/api/holds/{holdId}";
            if (!string.IsNullOrWhiteSpace(sessionId))
                url += $"?sessionId={Uri.EscapeDataString(sessionId)}";

            using var response = await _httpClient.DeleteAsync(url);
            if (response.IsSuccessStatusCode || response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
                return true;
            if (response.StatusCode == HttpStatusCode.Conflict)
                LastHoldError = ReadSafeError(await response.Content.ReadAsStringAsync());
            return false;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException)
        {
            LastHoldError = "Nie udało się potwierdzić zwolnienia rezerwacji. Spróbuj ponownie.";
            return false;
        }
    }

    public async Task<CreateHoldResponse?> RefreshHoldAsync(Guid holdId, string sessionId, int ttlMinutes = 10)
    {
        try
        {
            var url = $"{_baseUrl}/api/holds/{holdId}/refresh?sessionId={Uri.EscapeDataString(sessionId)}&ttlMinutes={ttlMinutes}";
            var response = await _httpClient.PostAsync(url, content: null);
            if (!response.IsSuccessStatusCode)
                return null;

            return await response.Content.ReadFromJsonAsync<CreateHoldResponse>(_jsonOptions);
        }
        catch (Exception)
        {
            return null;
        }
    }

    public async Task<GuestSessionResult?> CreateGuestSessionAsync(GuestSessionPayload payload)
    {
        try
        {
            var response = await _httpClient.PostAsJsonAsync($"{_baseUrl}/api/auth/guest-session", new
            {
                payload.FullName,
                payload.Email,
                payload.PhoneNumber,
                payload.Address,
                payload.DocumentNumber,
                payload.CompanyName,
                payload.Nip,
                payload.Notes
            });
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }
            return await response.Content.ReadFromJsonAsync<GuestSessionResult>(_jsonOptions);
        }
        catch (Exception)
        {
            return null;
        }
    }

    public async Task<bool> RequestGuestOrderAccessAsync(GuestOrderAccessRequest request)
    {
        try
        {
            var response = await _httpClient.PostAsJsonAsync(
                $"{_baseUrl}/api/auth/guest-order-access/request",
                request);
            return response.IsSuccessStatusCode;
        }
        catch (Exception)
        {
            return false;
        }
    }

    public async Task<GuestSessionResult?> RedeemGuestOrderAccessAsync(string token)
    {
        try
        {
            var response = await _httpClient.PostAsJsonAsync(
                $"{_baseUrl}/api/auth/guest-order-access/redeem",
                new { Token = token });
            if (!response.IsSuccessStatusCode)
                return null;

            return await response.Content.ReadFromJsonAsync<GuestSessionResult>(_jsonOptions);
        }
        catch (Exception)
        {
            return null;
        }
    }

    public async Task<RentalReviewDto?> PostRentalReviewAsync(CreateRentalReviewRequest request)
    {
        var response = await _httpClient.PostAsJsonAsync($"{_baseUrl}/api/reviews", request);
        await EnsureApiSuccessAsync(response);
        return await response.Content.ReadFromJsonAsync<RentalReviewDto>(_jsonOptions);
    }

    public async Task<List<RentalReviewDto>> GetTenantReviewsAsync(Guid tenantId, int page = 1, int pageSize = 20)
    {
        var url = $"{_baseUrl}/api/tenants/{tenantId}/reviews?page={page}&pageSize={pageSize}";
        var list = await _httpClient.GetFromJsonAsync<List<RentalReviewDto>>(url, _jsonOptions);
        return list ?? new List<RentalReviewDto>();
    }

    public async Task<ReviewSummaryDto> GetTenantReviewSummaryAsync(Guid tenantId)
    {
        var url = $"{_baseUrl}/api/tenants/{tenantId}/reviews/summary";
        var summary = await _httpClient.GetFromJsonAsync<ReviewSummaryDto>(url, _jsonOptions);
        return summary ?? new ReviewSummaryDto();
    }

    public async Task<List<RentalReviewDto>> GetReviewsAsync(int page = 1, int pageSize = 20)
    {
        var url = $"{_baseUrl}/api/reviews?page={page}&pageSize={pageSize}";
        var list = await _httpClient.GetFromJsonAsync<List<RentalReviewDto>>(url, _jsonOptions);
        return list ?? new List<RentalReviewDto>();
    }

    public async Task<ReviewSummaryDto> GetReviewSummaryAsync()
    {
        var url = $"{_baseUrl}/api/reviews/summary";
        var summary = await _httpClient.GetFromJsonAsync<ReviewSummaryDto>(url, _jsonOptions);
        return summary ?? new ReviewSummaryDto();
    }

    private static async Task EnsureApiSuccessAsync(HttpResponseMessage response)
    {
        if (response.IsSuccessStatusCode)
            return;

        var message = $"API zwróciło {(int)response.StatusCode} {response.ReasonPhrase}.";
        try
        {
            var body = await response.Content.ReadAsStringAsync();
            if (!string.IsNullOrWhiteSpace(body))
            {
                using var json = JsonDocument.Parse(body);
                if (json.RootElement.TryGetProperty("error", out var error) ||
                    json.RootElement.TryGetProperty("message", out error))
                {
                    message = error.GetString() ?? message;
                }
            }
        }
        catch (JsonException)
        {
            // Keep the status-based fallback for non-JSON responses.
        }

        throw new HttpRequestException(message, inner: null, response.StatusCode);
    }
}
