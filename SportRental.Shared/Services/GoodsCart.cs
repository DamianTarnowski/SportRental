using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.JSInterop;
using SportRental.Shared.Models;

namespace SportRental.Shared.Services;

/// <summary>Pozycja zakupu z ostatnio pokazaną ceną. <paramref name="Payment"/> wskazuje rozpoczętą płatność.</summary>
public sealed record GoodsLine(SaleProductDto Product, int Quantity, Guid? Payment = null)
{
    [JsonIgnore] public decimal Total => Product.Price * Quantity;
    [JsonIgnore] public string? Problem => Product.Available <= 0 ? "Towar jest teraz niedostępny. Usuń go z koszyka."
        : Product.Available < Quantity ? $"Zostało tylko {Product.Available} szt. Zmniejsz liczbę." : null;
}

/// <summary>
/// Towary do kupienia. To osobny koszyk, bo towar nie ma terminu ani rezerwacji:
/// sztuki schodzą ze stanu dopiero po zapłacie.
/// </summary>
public interface IGoodsCart
{
    event Action? Changed;
    IReadOnlyList<GoodsLine> Lines { get; }
    /// <summary>Zmienia się dopiero po zapłacie. Serwer po nim poznaje poprzednie próby i zamyka je przed otwarciem nowej.</summary>
    Guid PurchaseId { get; }
    int Count => Lines.Sum(line => line.Quantity);
    decimal Total => Lines.Sum(line => line.Total);

    Task LoadAsync();
    /// <summary>Zwraca powód odmowy albo null.</summary>
    Task<string?> AddAsync(SaleProductDto product, int quantity = 1);
    Task SetQuantityAsync(Guid productId, int quantity);
    /// <summary>Wczytuje aktualne ceny i stany oraz usuwa pozycje, które klient już opłacił.</summary>
    Task<bool> RefreshAsync(CancellationToken ct = default);
    /// <summary>False oznacza, że przeglądarka nie zapisała, które pozycje są właśnie opłacane.</summary>
    Task<bool> StartPaymentAsync(Guid? payment);
    Task CompletePaymentAsync(Guid payment);
    /// <summary>Zaczyna nowy zakup z tą samą zawartością, bo poprzedni jest już opłacony.</summary>
    Task RenewAsync();
}

public sealed class GoodsCart(IJSRuntime js, IGoodsApi api) : IGoodsCart
{
    private const string Key = "sport-rental-goods-cart";
    private const int MaxQuantity = 99;
    private const int MaxLines = 50;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private sealed record Saved(Guid PurchaseId, List<GoodsLine> Lines);
    private Task? _load;

    public event Action? Changed;
    public IReadOnlyList<GoodsLine> Lines { get; private set; } = [];
    public Guid PurchaseId { get; private set; } = Guid.NewGuid();

    public Task LoadAsync() => _load is { IsFaulted: false } ? _load : _load = LoadOnceAsync();

    private async Task LoadOnceAsync()
    {
        await ReadAsync();
        if (Lines.Count > 0)
            Changed?.Invoke();
    }

    // Druga karta mogła zmienić koszyk, dlatego każda zmiana zaczyna się od odczytu zapisu.
    private async Task ReadAsync()
    {
        try
        {
            var json = await js.InvokeAsync<string?>("localStorage.getItem", Key);
            var saved = string.IsNullOrWhiteSpace(json) ? null : JsonSerializer.Deserialize<Saved>(json, Json);
            if (saved is { PurchaseId: var id, Lines: { } lines } && id != Guid.Empty)
                (PurchaseId, Lines) = (id, [.. lines.Where(l => l is { Product: not null, Quantity: > 0 and <= MaxQuantity })]);
            else if (_load is not null)
                Lines = [];
        }
        catch (JsonException)
        {
            Lines = [];
        }
        catch (Exception ex) when (StorageFailed(ex))
        {
            // Zostaje zawartość z pamięci tego okna.
        }
    }

    private static bool StorageFailed(Exception ex) => ex is JSException or JSDisconnectedException or OperationCanceledException;

    public async Task<string?> AddAsync(SaleProductDto product, int quantity = 1)
    {
        await ReadAsync();
        var current = Lines.FirstOrDefault(l => l.Product.Id == product.Id);
        if (current is null && Lines.Count >= MaxLines)
            return "W koszyku jest już 50 różnych towarów. Opłać je albo usuń część.";
        var wanted = (current?.Quantity ?? 0) + quantity;
        if (wanted > Math.Min(product.Available, MaxQuantity))
            return product.Available <= 0 ? "Towar jest teraz niedostępny." : $"Masz już w koszyku wszystkie dostępne sztuki ({current?.Quantity ?? 0}).";
        return await SaveAsync(current is null
            ? [.. Lines, new(product, wanted)]
            : [.. Lines.Select(l => l.Product.Id == product.Id ? new GoodsLine(product, wanted) : l)])
            ? null : "Przeglądarka nie zapisała koszyka. Sprawdź jej ustawienia prywatności.";
    }

    public async Task SetQuantityAsync(Guid productId, int quantity)
    {
        await ReadAsync();
        await SaveAsync(quantity <= 0
            ? [.. Lines.Where(l => l.Product.Id != productId)]
            : [.. Lines.Select(l => l.Product.Id == productId ? new GoodsLine(l.Product, Math.Min(quantity, MaxQuantity)) : l)]);
    }

    public async Task<bool> RefreshAsync(CancellationToken ct = default)
    {
        await LoadAsync();
        if (Lines.Count == 0)
            return true;
        try
        {
            // Klient mógł zapłacić i zamknąć stronę potwierdzenia.
            if (Lines.Any(l => l.Payment.HasValue))
            {
                var paid = (await api.ReadPurchasesAsync(ct)).Select(p => p.CheckoutReference).OfType<Guid>().ToHashSet();
                foreach (var payment in Lines.Select(l => l.Payment).OfType<Guid>().Distinct().Where(paid.Contains).ToList())
                    await CompletePaymentAsync(payment);
                if (Lines.Count == 0)
                    return true;
            }

            var fresh = (await api.ReadAsync(ids: [.. Lines.Select(l => l.Product.Id)], take: MaxLines, ct: ct)).Items.ToDictionary(p => p.Id);
            GoodsLine[] updated = [.. Lines.Select(l => l with { Product = fresh.GetValueOrDefault(l.Product.Id) ?? l.Product with { Available = 0 } })];
            Lines = updated;
            await WriteAsync();
            Changed?.Invoke();
            return true;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or IOException || ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            return false;
        }
    }

    public Task<bool> StartPaymentAsync(Guid? payment)
    {
        if (payment is null || Lines.Count == 0)
            return Task.FromResult(true);
        Lines = [.. Lines.Select(l => l with { Payment = payment })];
        return WriteAsync();
    }

    public async Task CompletePaymentAsync(Guid payment)
    {
        await ReadAsync();
        // Pozycja zmieniona po rozpoczęciu płatności nie ma już jej znacznika, więc zostaje w koszyku.
        if (Lines.Any(l => l.Payment == payment))
        {
            PurchaseId = Guid.NewGuid();
            await SaveAsync([.. Lines.Where(l => l.Payment != payment)]);
        }
    }

    public async Task RenewAsync()
    {
        await ReadAsync();
        PurchaseId = Guid.NewGuid();
        await SaveAsync(Lines);
    }

    private async Task<bool> SaveAsync(IReadOnlyList<GoodsLine> lines)
    {
        Lines = lines;
        var saved = await WriteAsync();
        Changed?.Invoke();
        return saved;
    }

    private async Task<bool> WriteAsync()
    {
        try
        {
            await js.InvokeVoidAsync("localStorage.setItem", Key, JsonSerializer.Serialize(new Saved(PurchaseId, [.. Lines]), Json));
            return true;
        }
        catch (Exception ex) when (StorageFailed(ex))
        {
            return false;
        }
    }
}
