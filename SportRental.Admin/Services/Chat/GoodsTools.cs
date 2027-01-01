using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using SportRental.Admin.Services.Ai;
using SportRental.Admin.Services.Logging;
using SportRental.Admin.Services.Sales;
using SportRental.Admin.Services.Search;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;
using SportRental.Shared.Formatting;
using SportRental.Shared.Time;

namespace SportRental.Admin.Services.Chat;

public sealed record NewGoods
{
    [JsonPropertyName("name")] public string? Name { get; init; }
    [JsonPropertyName("price")] public decimal? Price { get; init; }
    [JsonPropertyName("stock")] public int? Stock { get; init; }
    [JsonPropertyName("producer")] public string? Producer { get; init; }
    [JsonPropertyName("category")] public string? Category { get; init; }
    [JsonPropertyName("description")] public string? Description { get; init; }
    [JsonPropertyName("visible")] public bool? Visible { get; init; }
    [JsonPropertyName("confirm")] public bool? Confirm { get; init; }
}

public sealed record GoodsEdit
{
    [JsonPropertyName("goods")] public string? Goods { get; init; }
    [JsonPropertyName("price")] public decimal? Price { get; init; }
    [JsonPropertyName("stock")] public int? Stock { get; init; }
    [JsonPropertyName("stock_change")] public int? StockChange { get; init; }
    [JsonPropertyName("visible")] public bool? Visible { get; init; }
    [JsonPropertyName("confirm")] public bool? Confirm { get; init; }
}

/// <summary>Towary na sprzedaż w rozmowie z asystentem: stan, zamówienia, dodanie i zmiana.</summary>
public sealed class GoodsTools(
    IDbContextFactory<ApplicationDbContext> factory, SaleProducts products, IAuditLogger audit, IMemoryCache cache)
{
    private const int LowStock = 3;

    /// <summary>Tyle towarów model dostaje w całości. Sam lepiej pozna, że klister to też wosk, niż wyszukiwanie po słowach.</summary>
    private const int WholeList = 40;
    private readonly AiProposals _proposals = new(cache);

    public async Task<string> ReadStatusAsync(Guid tenantId, string? query, CancellationToken ct)
    {
        await using var db = await factory.CreateTenantDbContextAsync(tenantId, ct);
        var goods = db.SaleProducts.AsNoTracking().Where(p => !p.IsDeleted);
        var total = await goods.CountAsync(ct);
        var found = total <= WholeList ? [] : await FindAsync(goods, query, ct);
        var matched = found.Count > 0;
        if (!matched)
            found = await goods.OrderBy(p => p.Name).ThenBy(p => p.Id).Take(WholeList).ToListAsync(ct);
        return JsonSerializer.Serialize(new
        {
            total,
            outOfStock = await goods.CountAsync(p => p.StockQuantity == 0, ct),
            lowStock = await goods.CountAsync(p => p.StockQuantity > 0 && p.StockQuantity <= LowStock, ct),
            shippingPrice = await db.Tenants.Where(t => t.Id == tenantId).Select(t => t.SaleShippingPrice).SingleOrDefaultAsync(ct),
            note = matched ? null : total <= WholeList ? "To wszystkie towary sklepu. Wybierz te, o które chodzi." : "Nic nie pasuje do pytania. To początek listy towarów.",
            goods = found.Select(Describe)
        });
    }

    public async Task<string> ReadOrdersAsync(Guid tenantId, bool onlyOpen, CancellationToken ct)
    {
        await using var db = await factory.CreateTenantDbContextAsync(tenantId, ct);
        var orders = db.SaleOrders.AsNoTracking();
        var recent = await orders
            .Where(o => !onlyOpen || o.Status == SaleOrderStatus.Paid || o.Status == SaleOrderStatus.Ready ||
                o.Status == SaleOrderStatus.Shipped || o.Status == SaleOrderStatus.Cancelled)
            .OrderByDescending(o => o.CreatedAtUtc).ThenBy(o => o.Id).Take(15).Include(o => o.Lines).ToListAsync(ct);
        return JsonSerializer.Serialize(new
        {
            toShip = await orders.CountAsync(o => o.Status == SaleOrderStatus.Paid && o.Delivery == SaleDelivery.Shipping, ct),
            toPrepare = await orders.CountAsync(o => o.Status == SaleOrderStatus.Paid && o.Delivery == SaleDelivery.Pickup, ct),
            waitingForPickup = await orders.CountAsync(o => o.Status == SaleOrderStatus.Ready, ct),
            waitingForRefund = await orders.CountAsync(o => o.Status == SaleOrderStatus.Cancelled, ct),
            orders = recent.Select(o => new
            {
                number = o.Number,
                status = SaleText.Status(o),
                buyer = o.BuyerName,
                total = o.TotalAmount,
                createdAt = o.CreatedAtUtc.ToPolishTime(),
                lines = o.Lines.Select(l => new { name = l.Name, quantity = l.Quantity })
            })
        });
    }

    public async Task<string> AddAsync(Guid tenantId, NewGoods goods, AiActor actor, string requestId, CancellationToken ct)
    {
        var draft = new SaleProductDraft
        {
            Name = goods.Name?.Trim() ?? string.Empty, Price = goods.Price ?? 0m, Stock = goods.Stock ?? 0, Producer = goods.Producer,
            Category = goods.Category, Description = goods.Description, IsActive = goods.Visible ?? false
        };
        if (SaleProducts.Problem(draft) is { } problem)
            return Refused(problem);

        await using var db = await factory.CreateTenantDbContextAsync(tenantId, ct);
        var name = draft.Name.ToLower();
        if (await db.SaleProducts.AsNoTracking().FirstOrDefaultAsync(p => !p.IsDeleted && p.Name.ToLower() == name, ct) is { } same)
            return Refused($"Towar „{same.Name}” już jest w ofercie, na stanie {same.StockQuantity} szt. Można zmienić jego cenę lub stan.");

        var summary = $"Nowy towar: {draft.Name}, {draft.Price.Pln()}, {draft.Stock} szt., {(draft.IsActive ? "widoczny dla klientów" : "ukryty przed klientami")}";
        return await SaveAsync(db, tenantId, draft, actor, goods.Confirm ?? false, new AiProposal("add_goods", name, summary,
            JsonSerializer.SerializeToNode(goods)!.AsObject(),
            string.Join('\n', summary, draft.Producer?.Trim(), draft.Category?.Trim(), draft.Description?.Trim()), requestId), ct);
    }

    public async Task<string> ChangeAsync(Guid tenantId, GoodsEdit edit, AiActor actor, string requestId, CancellationToken ct)
    {
        await using var db = await factory.CreateTenantDbContextAsync(tenantId, ct);
        var found = await FindAsync(db.SaleProducts.AsNoTracking().Where(p => !p.IsDeleted), edit.Goods, ct);
        if (found is not [var product])
            return JsonSerializer.Serialize(new
            {
                error = found.Count == 0 ? "goods_not_found" : "goods_ambiguous",
                details = found.Count == 0 ? $"Nie ma towaru „{edit.Goods}”." : "Pasuje kilka towarów. Zapytaj, o który chodzi.",
                candidates = found.Take(8).Select(Describe)
            });

        if (edit is { Stock: not null, StockChange: not null })
            return Refused("Podaj nowy stan albo zmianę stanu, nie obie wartości naraz.");
        var draft = SaleProductDraft.From(product);
        draft.Price = edit.Price ?? draft.Price;
        draft.Stock = edit.Stock ?? draft.Stock + (edit.StockChange ?? 0);
        draft.IsActive = edit.Visible ?? draft.IsActive;
        if (SaleProducts.Problem(draft) is { } problem)
            return Refused(problem);

        List<string> changes = [];
        if (draft.Price != product.Price)
            changes.Add($"cena {product.Price.Pln()} → {draft.Price.Pln()}");
        if (draft.Stock != product.StockQuantity)
            changes.Add($"stan {product.StockQuantity} → {draft.Stock} szt.");
        if (draft.IsActive != product.IsActive)
            changes.Add(draft.IsActive ? "widoczny dla klientów" : "ukryty przed klientami");
        if (changes.Count == 0)
            return Refused($"Towar „{product.Name}” ma już takie wartości.");

        // Podpis obejmuje stan z podglądu: jeśli towar zmieni się przed zgodą, człowiek zobaczy nową propozycję.
        return await SaveAsync(db, tenantId, draft, actor, edit.Confirm ?? false, new AiProposal("change_goods", product.Id.ToString("N"),
            $"{product.Name}: {string.Join(", ", changes)}",
            JsonSerializer.SerializeToNode(edit with { Goods = product.Id.ToString() })!.AsObject(), string.Join('|', changes), requestId), ct);
    }

    private async Task<string> SaveAsync(
        ApplicationDbContext db, Guid tenantId, SaleProductDraft draft, AiActor actor, bool confirmed, AiProposal proposal, CancellationToken ct)
    {
        var mode = await WriteToolService.GetTenantAiWriteModeAsync(db, tenantId, ct);
        if (_proposals.MustAsk(mode, confirmed, tenantId, actor, proposal))
        {
            await audit.LogTenantActionAsync(tenantId, "AiWrite.Suggest.Goods", nameof(SaleProduct), draft.Id, $"Propozycja. {proposal.Summary}",
                actor.UserId, actor.Name, cancellationToken: ct);
            return AiProposals.Preview(proposal, mode, new { draft.Name, draft.Price, draft.Stock, draft.Producer, draft.Category, draft.Description, visible = draft.IsActive });
        }

        return await products.SaveByAssistantAsync(tenantId, [draft], actor, proposal.Summary, mode == AiWriteMode.Suggest, ct) switch
        {
            GoodsBatchSaved saved => JsonSerializer.Serialize(new { saved = true, mode = mode.ToString(), summary = saved.Change.Summary, goods = Describe(saved.Products[0]) }),
            SaleRefused refused => Refused(refused.Message)
        };
    }

    /// <summary>Dokładna nazwa wygrywa z fragmentem. Słowa skracamy do rdzenia, bo pytania są w odmianie („wosków Swixa”).</summary>
    private static async Task<List<SaleProduct>> FindAsync(IQueryable<SaleProduct> goods, string? query, CancellationToken ct)
    {
        var text = query?.Trim();
        if (string.IsNullOrEmpty(text))
            return [];
        if (Guid.TryParse(text, out var id))
            return await goods.Where(p => p.Id == id).ToListAsync(ct);

        var lower = text.ToLower();
        if (await goods.Where(p => p.Name.ToLower() == lower).Take(2).ToListAsync(ct) is { Count: > 0 } exact)
            return exact;
        string[] words = [.. lower.Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(w => w.Length > 1).Take(8)];
        if (words.Length == 0)
            return [];
        foreach (var word in words)
        {
            var stem = word.Length <= 4 || word.Any(char.IsDigit) ? word : word[..Math.Max(4, word.Length - 2)];
            var pattern = PolishSearch.Pattern(stem);
            goods = goods.Where(p => EF.Functions.Like(PolishSearch.Plain(p.Name), pattern, "\\")
                || (p.Producer != null && EF.Functions.Like(PolishSearch.Plain(p.Producer), pattern, "\\"))
                || (p.Category != null && EF.Functions.Like(PolishSearch.Plain(p.Category), pattern, "\\")));
        }
        return await goods.OrderBy(p => p.Name).ThenBy(p => p.Id).Take(20).ToListAsync(ct);
    }

    private static object Describe(SaleProduct product) => new
    {
        id = product.Id,
        name = product.Name,
        producer = product.Producer,
        category = product.Category,
        price = product.Price,
        stock = product.StockQuantity,
        visibleToCustomers = product.IsActive
    };

    private static string Refused(string reason) => JsonSerializer.Serialize(new { error = "refused", details = reason });
}
