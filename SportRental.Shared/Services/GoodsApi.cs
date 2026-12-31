using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using SportRental.Shared.Models;

namespace SportRental.Shared.Services;

/// <summary>Towary na sprzedaż i zakupy klienta.</summary>
public interface IGoodsApi
{
    Task<SaleProductPage> ReadAsync(Guid? tenantId = null, IReadOnlyCollection<Guid>? ids = null, string? search = null, int take = 60, CancellationToken ct = default);
    Task<CheckoutStartResult> StartCheckoutAsync(CreateGoodsCheckoutRequest request, CancellationToken ct = default);

    /// <summary>Zakupy zalogowanego klienta albo gościa. Bez sesji lista jest pusta.</summary>
    Task<IReadOnlyList<PurchaseDto>> ReadPurchasesAsync(CancellationToken ct = default);
}

public sealed class GoodsApi(HttpClient http) : IGoodsApi
{
    private sealed record Refusal(string? Code, string? Error);

    public async Task<SaleProductPage> ReadAsync(
        Guid? tenantId = null, IReadOnlyCollection<Guid>? ids = null, string? search = null, int take = 60, CancellationToken ct = default)
    {
        List<string> query = [$"take={take.ToString(CultureInfo.InvariantCulture)}"];
        if (tenantId is { } tenant && tenant != Guid.Empty)
            query.Add($"tenantId={tenant:D}");
        query.AddRange((ids ?? []).Select(id => $"ids={id:D}"));
        if (!string.IsNullOrWhiteSpace(search))
            query.Add($"search={Uri.EscapeDataString(search.Trim())}");
        return await http.GetFromJsonAsync<SaleProductPage>($"api/goods?{string.Join('&', query)}", ct) ?? new([], 0);
    }

    public async Task<CheckoutStartResult> StartCheckoutAsync(CreateGoodsCheckoutRequest request, CancellationToken ct = default)
    {
        using var response = await http.PostAsJsonAsync("api/checkout/create-goods-session", request, ct);
        if (response.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.BadRequest)
        {
            var refusal = await response.Content.ReadFromJsonAsync<Refusal>(ct);
            if (refusal?.Code == CheckoutPriceChanged.Code)
                return new CheckoutPriceChanged();
            if (refusal?.Code == PurchaseSettled.Code)
                return new PurchaseSettled();
            return new ReservationRefused(refusal?.Error is { Length: > 0 and <= 300 } reason
                ? reason : "Nie można rozpocząć płatności. Sprawdź koszyk i spróbuj ponownie.");
        }
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<CheckoutSessionResponse>(ct)
            ?? throw new InvalidOperationException("Brak adresu płatności w odpowiedzi serwera.");
    }

    public async Task<IReadOnlyList<PurchaseDto>> ReadPurchasesAsync(CancellationToken ct = default)
    {
        using var response = await http.GetAsync("api/my-purchases", ct);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            return [];
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<List<PurchaseDto>>(ct) ?? [];
    }
}
