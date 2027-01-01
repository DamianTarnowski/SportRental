using Microsoft.EntityFrameworkCore;
using SportRental.Admin.Services.Ai;
using SportRental.Admin.Services.Logging;
using SportRental.Admin.Services.Search;
using SportRental.Admin.Services.Storage;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;
using SportRental.Shared.Formatting;

namespace SportRental.Admin.Services.Sales;

/// <summary>Formularz towaru. <see cref="StockSeen"/> to stan z chwili otwarcia, żeby zapis nie cofnął sprzedaży z tej minuty.</summary>
public sealed record SaleProductDraft
{
    public Guid? Id { get; init; }
    public string Name { get; set; } = string.Empty;
    public string? Category { get; set; }
    public string? Producer { get; set; }
    public string? Description { get; set; }
    public decimal Price { get; set; }
    public int Stock { get; set; }
    public int StockSeen { get; init; }

    /// <summary>Zmienia tylko stan. Cena, opis i widoczność zostają takie, jakie są w chwili zapisu.</summary>
    public bool StockOnly { get; init; }
    public bool IsActive { get; set; }
    public string? ImageUrl { get; set; }

    /// <summary>Dane z chwili otwarcia. Zapis zmienia tylko to, co ktoś poprawił, więc druga otwarta karta nie cofnie nowej ceny.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public SaleProductDraft? Seen { get; init; }

    public static SaleProductDraft From(SaleProduct product)
    {
        var seen = new SaleProductDraft
        {
            Id = product.Id, Name = product.Name, Category = product.Category, Producer = product.Producer, Description = product.Description,
            Price = product.Price, Stock = product.StockQuantity, StockSeen = product.StockQuantity, IsActive = product.IsActive, ImageUrl = product.ImageUrl
        };
        return seen with { Seen = seen };
    }
}

public sealed record SaleProductSaved(SaleProduct Product, string? Warning = null);
public union SaleProductResult(SaleProductSaved, SaleRefused);

public sealed record GoodsBatchSaved(AiChange Change, IReadOnlyList<SaleProduct> Products);
public union GoodsBatchResult(GoodsBatchSaved, SaleRefused);

public sealed record SaleProductList(IReadOnlyList<SaleProduct> Items, int Page, int Total)
{
    public const int Size = 24;
    public int Pages => Math.Max(1, (int)Math.Ceiling((double)Total / Size));
}

/// <summary>Towary sklepu od strony obsługi: lista, zapis, ukrycie i usunięcie.</summary>
public sealed class SaleProducts(
    IDbContextFactory<ApplicationDbContext> factory, ImageVariantService images, IAuditLogger audit, ILogger<SaleProducts> logger)
{
    /// <summary>Tyle pozycji mieści jedna faktura z hurtowni, a jeden zapis nie blokuje sprzedaży na długo.</summary>
    public const int MaxBatch = 100;

    public async Task<SaleProductList> ReadAsync(Guid tenantId, string? search, int page, CancellationToken ct = default)
    {
        await using var db = await factory.CreateTenantDbContextAsync(tenantId, ct);
        var query = db.SaleProducts.AsNoTracking().Where(p => !p.IsDeleted);
        if (!string.IsNullOrWhiteSpace(search))
        {
            var pattern = PolishSearch.Pattern(search);
            query = query.Where(p => EF.Functions.Like(PolishSearch.Plain(p.Name), pattern, "\\")
                || (p.Category != null && EF.Functions.Like(PolishSearch.Plain(p.Category), pattern, "\\"))
                || (p.Producer != null && EF.Functions.Like(PolishSearch.Plain(p.Producer), pattern, "\\")));
        }

        var total = await query.CountAsync(ct);
        var number = Math.Clamp(page, 1, new SaleProductList([], 1, total).Pages);
        var items = await query.OrderBy(p => p.Name).ThenBy(p => p.Id)
            .Skip((number - 1) * SaleProductList.Size).Take(SaleProductList.Size).ToListAsync(ct);
        return new(items, number, total);
    }

    public async Task<SaleProductResult> SaveAsync(Guid tenantId, SaleProductDraft draft, byte[]? photo = null, CancellationToken ct = default)
    {
        if (Problem(draft) is { } problem)
            return new SaleRefused(problem);

        var result = await PostgresSerializationRetry.ExecuteConditionalAsync<SaleProductResult>(factory, async (db, postgres, token) =>
        {
            var locked = draft.Id is { } id ? await SaleOrders.LockStockAsync(db, postgres, tenantId, [id], token) : [];
            if (Apply(db, tenantId, draft, locked, out var product) is { } refused)
                return (refused, false);
            await db.SaveChangesAsync(token);
            return (new SaleProductSaved(product!), true);
        }, tenantId, cancellationToken: ct);

        if (result is not SaleProductSaved saved)
            return result;
        if (photo is { Length: > 0 })
            saved = await SavePhotoAsync(saved.Product, photo, ct);
        await audit.LogTenantActionAsync(tenantId, draft.Id is null ? "SaleProductCreate" : "SaleProductUpdate", nameof(SaleProduct),
            saved.Product.Id, $"{(draft.Id is null ? "Dodano" : "Zmieniono")} towar „{saved.Product.Name}”: {saved.Product.Price.Pln()}, stan {saved.Product.StockQuantity} szt.",
            cancellationToken: ct);
        return saved;
    }

    /// <summary>Zapis asystenta: wszystkie towary albo żaden, razem z wpisem, który pozwala cofnąć całość.</summary>
    public async Task<GoodsBatchResult> SaveByAssistantAsync(
        Guid tenantId, IReadOnlyList<SaleProductDraft> drafts, AiActor actor, string summary, bool confirmed, CancellationToken ct = default)
    {
        if (drafts.Count is 0 or > MaxBatch)
            return new SaleRefused($"Jednorazowo można zapisać od 1 do {MaxBatch} towarów.");
        foreach (var draft in drafts)
        {
            if (Problem(draft) is { } problem)
                return new SaleRefused(drafts.Count == 1 ? problem : $"„{draft.Name.Trim()}”: {problem}");
        }
        if (drafts.GroupBy(d => d.Name.Trim(), StringComparer.OrdinalIgnoreCase).FirstOrDefault(same => same.Count() > 1) is { } twice)
            return new SaleRefused($"„{twice.Key}” jest na liście dwa razy. Zostaw jedną pozycję i popraw liczbę sztuk.");

        var result = await PostgresSerializationRetry.ExecuteConditionalAsync<GoodsBatchResult>(factory, async (db, postgres, token) =>
        {
            var locked = await SaleOrders.LockStockAsync(db, postgres, tenantId, [.. drafts.Select(d => d.Id).OfType<Guid>().Distinct()], token);
            List<SaleProduct> products = [];
            List<AiChangeStep> steps = [];
            foreach (var draft in drafts)
            {
                var before = draft.Id is { } id && locked.TryGetValue(id, out var found) ? (found.StockQuantity, found.Price, found.IsActive) : default;
                if (Apply(db, tenantId, draft, locked, out var product) is { } refused)
                    return (refused, false);
                products.Add(product!);
                steps.Add(new GoodsStep(product!.Id, draft.Id is null, product.StockQuantity - before.StockQuantity,
                    before.Price, product.Price, before.IsActive, product.IsActive));
            }

            var change = AiChanges.Add(db, tenantId, actor, summary, steps);
            await db.SaveChangesAsync(token);
            return (new GoodsBatchSaved(change, products), true);
        }, tenantId, cancellationToken: ct);

        if (result is GoodsBatchSaved saved)
            await audit.LogTenantActionAsync(tenantId, confirmed ? "AiWrite.Confirmed.Goods" : "AiWrite.AutoExecute.Goods", nameof(AiChange),
                saved.Change.Id, saved.Change.Summary, actor.UserId, actor.Name, cancellationToken: ct);
        return result;
    }

    public async Task<SaleProductResult> SetActiveAsync(Guid tenantId, Guid id, bool active, CancellationToken ct = default) =>
        await ChangeAsync(tenantId, id, product => product.IsActive = active, active ? "Pokazano klientom" : "Ukryto przed klientami", ct);

    /// <summary>Usuwa z oferty. Stare zamówienia i faktury dalej mają swój towar.</summary>
    public async Task<SaleProductResult> DeleteAsync(Guid tenantId, Guid id, CancellationToken ct = default) =>
        await ChangeAsync(tenantId, id, product => (product.IsDeleted, product.IsActive) = (true, false), "Usunięto", ct);

    public async Task<decimal?> ReadShippingPriceAsync(Guid tenantId, CancellationToken ct = default)
    {
        await using var db = await factory.CreateTenantDbContextAsync(tenantId, ct);
        return await db.Tenants.AsNoTracking().Where(t => t.Id == tenantId).Select(t => t.SaleShippingPrice).SingleOrDefaultAsync(ct);
    }

    /// <summary>Null wyłącza wysyłkę.</summary>
    public async Task<SaleRefused?> SetShippingPriceAsync(Guid tenantId, decimal? price, CancellationToken ct = default)
    {
        if (price is < 0m or > 1000m || price is { } value && value != decimal.Round(value, 2))
            return new("Cena wysyłki musi mieścić się między 0 a 1000 zł.");
        await using var db = await factory.CreateTenantDbContextAsync(tenantId, ct);
        var tenant = await db.Tenants.SingleOrDefaultAsync(t => t.Id == tenantId, ct);
        if (tenant is null)
            return new("Nie znaleziono wypożyczalni.");
        tenant.SaleShippingPrice = price;
        await db.SaveChangesAsync(ct);
        await audit.LogTenantActionAsync(tenantId, "SaleShippingPrice", nameof(Tenant), tenantId,
            price is null ? "Wyłączono wysyłkę towarów" : $"Cena wysyłki towarów: {price.Pln()}", cancellationToken: ct);
        return null;
    }

    private static SaleRefused? Apply(
        ApplicationDbContext db, Guid tenantId, SaleProductDraft draft, Dictionary<Guid, SaleProduct> locked, out SaleProduct? product)
    {
        if (draft.Id is { } id)
        {
            product = locked.GetValueOrDefault(id);
            if (product is null or { IsDeleted: true })
                return new("Towar został usunięty. Odśwież listę.");
            // Zmieniamy stan o różnicę wpisaną w formularzu. Sztuki sprzedane w międzyczasie pozostają odjęte.
            var stock = product.StockQuantity + draft.Stock - draft.StockSeen;
            if (stock < 0)
                return new($"W międzyczasie sprzedano ten towar i na stanie jest {product.StockQuantity} szt. Wpisz stan ponownie.");
            product.StockQuantity = stock;
            if (draft.StockOnly)
            {
                product.UpdatedAtUtc = DateTime.UtcNow;
                return null;
            }
        }
        else
        {
            product = new SaleProduct { Id = Guid.NewGuid(), TenantId = tenantId, CreatedAtUtc = DateTime.UtcNow, StockQuantity = draft.Stock };
            db.SaleProducts.Add(product);
        }

        var seen = draft.Seen;
        product.Name = Edited(draft.Name.Trim(), seen?.Name ?? string.Empty, product.Name);
        product.Category = Edited(SaleOrders.Clean(draft.Category, 100), seen?.Category, product.Category);
        product.Producer = Edited(SaleOrders.Clean(draft.Producer, 100), seen?.Producer, product.Producer);
        product.Description = Edited(SaleOrders.Clean(draft.Description, 5000), seen?.Description, product.Description);
        product.Price = Edited(draft.Price, seen?.Price ?? 0m, product.Price);
        product.IsActive = Edited(draft.IsActive, seen?.IsActive ?? false, product.IsActive);
        product.UpdatedAtUtc = DateTime.UtcNow;
        var url = Edited(SaleOrders.Clean(draft.ImageUrl, 2000), seen?.ImageUrl, product.ImageUrl);
        if (!string.Equals(product.ImageUrl, url, StringComparison.Ordinal))
        {
            // Obok ręcznie podanego adresu nie ma wariantów rozmiaru.
            (product.ImageUrl, product.ImageBasePath, product.ImageVariantWidths) = (url, null, null);
        }
        return null;

        T Edited<T>(T written, T opened, T current) => seen is not null && EqualityComparer<T>.Default.Equals(written, opened) ? current : written;
    }

    internal static string? Problem(SaleProductDraft draft)
    {
        if (draft.Name.Trim().Length is < 2 or > 200)
            return "Podaj nazwę towaru od 2 do 200 znaków.";
        if (draft.Price is <= 0m or > 100_000m || draft.Price != decimal.Round(draft.Price, 2))
            return "Podaj cenę większą od zera, z dokładnością do grosza.";
        return draft.Stock is < 0 or > 100_000 ? "Podaj stan od 0 do 100 000 sztuk." : null;
    }

    private async Task<SaleProductResult> ChangeAsync(Guid tenantId, Guid id, Action<SaleProduct> change, string verb, CancellationToken ct)
    {
        var result = await PostgresSerializationRetry.ExecuteConditionalAsync<SaleProductResult>(factory, async (db, postgres, token) =>
        {
            var product = (await SaleOrders.LockStockAsync(db, postgres, tenantId, [id], token)).GetValueOrDefault(id);
            if (product is null or { IsDeleted: true })
                return (new SaleRefused("Towar został już usunięty. Odśwież listę."), false);
            change(product);
            product.UpdatedAtUtc = DateTime.UtcNow;
            await db.SaveChangesAsync(token);
            return (new SaleProductSaved(product), true);
        }, tenantId, cancellationToken: ct);
        if (result is SaleProductSaved saved)
            await audit.LogTenantActionAsync(tenantId, "SaleProductUpdate", nameof(SaleProduct), id, $"{verb} towar „{saved.Product.Name}”", cancellationToken: ct);
        return result;
    }

    private async Task<SaleProductSaved> SavePhotoAsync(SaleProduct product, byte[] photo, CancellationToken ct)
    {
        try
        {
            using var content = new MemoryStream(photo);
            var (basePath, url, variants) = await images.SaveProductImageAsync(product.TenantId, product.Id, "image.jpg", content, ct);
            await using var db = await factory.CreateTenantDbContextAsync(product.TenantId, ct);
            var current = await db.SaleProducts.SingleAsync(p => p.Id == product.Id, ct);
            (current.ImageBasePath, current.ImageUrl, current.ImageVariantWidths) = (basePath, url, [.. variants.Keys.Order()]);
            current.UpdatedAtUtc = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
            return new(current);
        }
        catch (InvalidDataException ex)
        {
            return new(product, $"Towar zapisany, ale bez zdjęcia. {ex.Message}");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Błąd zapisu zdjęcia towaru {ProductId}", product.Id);
            return new(product, "Towar zapisany, ale nie udało się zapisać zdjęcia. Wgraj je ponownie.");
        }
    }
}
