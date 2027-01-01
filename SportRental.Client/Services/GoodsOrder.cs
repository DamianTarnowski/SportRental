using System.Text.Json;
using Microsoft.JSInterop;
using SportRental.Shared.Models;
using SportRental.Shared.Services;

namespace SportRental.Client.Services;

/// <summary>Wybór dostawy do zamówienia. Jeden adres dotyczy wszystkich paczek, ale każdy sklep nadaje własną.</summary>
public sealed class GoodsOrder(IGoodsCart cart)
{
    private readonly HashSet<Guid> _shipped = [];

    public sealed record Shop(Guid Id, string Name, string? City, IReadOnlyList<GoodsLine> Lines, decimal? ShippingPrice, bool Shipped)
    {
        public decimal Total => Lines.Sum(l => l.Total) + (Shipped ? ShippingPrice ?? 0m : 0m);
    }

    public string Street { get; set; } = string.Empty;
    public string PostalCode { get; set; } = string.Empty;
    public string City { get; set; } = string.Empty;

    public bool Any => cart.Lines.Count > 0;
    public IReadOnlyList<Shop> Shops => [.. cart.Lines.GroupBy(l => l.Product.TenantId).Select(group =>
    {
        var first = group.First().Product;
        return new Shop(group.Key, first.TenantName, first.City, [.. group], first.ShippingPrice, first.ShippingPrice.HasValue && _shipped.Contains(group.Key));
    }).OrderBy(shop => shop.Name, StringComparer.CurrentCultureIgnoreCase)];

    public decimal ItemsTotal => cart.Total;
    public decimal ShippingTotal => Shops.Where(s => s.Shipped).Sum(s => s.ShippingPrice ?? 0m);
    public decimal Total => ItemsTotal + ShippingTotal;
    public bool NeedsAddress => Shops.Any(s => s.Shipped);

    internal const string Key = "sport-rental-goods-delivery";
    private sealed record Choice(Guid Purchase, Guid[] Shipped, string? Street, string? PostalCode, string? City);

    /// <summary>Wybór z tej karty przeglądarki, żeby odświeżenie strony nie kasowało adresu. Po zapłacie zakup ma nowy numer, więc stary adres już nie wraca.</summary>
    public async Task<bool> RestoreAsync(IJSRuntime js)
    {
        try
        {
            if (await js.InvokeAsync<string?>("sessionStorage.getItem", Key) is not { Length: > 0 } json ||
                JsonSerializer.Deserialize<Choice>(json) is not { Shipped: { } shipped } choice || choice.Purchase != cart.PurchaseId)
                return false;
            _shipped.UnionWith(shipped);
            (Street, PostalCode, City) = (choice.Street ?? "", choice.PostalCode ?? "", choice.City ?? "");
            return true;
        }
        catch (Exception ex) when (ex is JSException or JSDisconnectedException or OperationCanceledException or JsonException)
        {
            return false;
        }
    }

    public async Task RememberAsync(IJSRuntime js)
    {
        try
        {
            await js.InvokeVoidAsync("sessionStorage.setItem", Key, JsonSerializer.Serialize(new Choice(cart.PurchaseId, [.. _shipped], Street, PostalCode, City)));
        }
        catch (Exception ex) when (ex is JSException or JSDisconnectedException or OperationCanceledException)
        {
            // Zakup działa dalej, tylko odświeżenie strony skasuje wybór.
        }
    }

    public void Ship(Guid shop, bool ship)
    {
        if (ship) _shipped.Add(shop);
        else _shipped.Remove(shop);
    }

    /// <summary>Co klient musi poprawić przed płatnością.</summary>
    public string? Problem => cart.Lines.FirstOrDefault(l => l.Problem is not null) is { } line
        ? $"{line.Product.Name}: {line.Problem}"
        : NeedsAddress ? new ShippingAddress(Street, PostalCode, City).Problem() : null;

    public IReadOnlyList<CheckoutSaleRequest>? ToRequest() => !Any ? null :
    [
        .. Shops.Select(shop => new CheckoutSaleRequest(shop.Id,
            [.. shop.Lines.Select(l => new CheckoutSaleItem(l.Product.Id, l.Quantity, l.Product.Price))],
            shop is { Shipped: true, ShippingPrice: { } price }
                ? new CheckoutShipping(new ShippingAddress(Street, PostalCode, City).Normalized(), price) : null))
    ];
}
