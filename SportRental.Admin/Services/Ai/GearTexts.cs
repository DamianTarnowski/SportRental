using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using SportRental.Admin.Services.Logging;
using SportRental.Admin.Services.Sales;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;
using Ziarno;
using Ziarno.Budgets;
using Ziarno.Extraction;
using Ziarno.Polish;
using Ziarno.Tools;
using AiChatMessage = Microsoft.Extensions.AI.ChatMessage;

namespace SportRental.Admin.Services.Ai;

/// <param name="ProductId">Opisywany sprzęt.</param>
/// <param name="Name">Nazwa z oferty.</param>
/// <param name="Before">Opis w chwili pisania. Zapis nie nadpisze nowszego.</param>
/// <param name="Text">Propozycja, którą właściciel może poprawić.</param>
public sealed record GearText(Guid ProductId, string Name, string? Before, string Text);

/// <param name="Items">Gotowe propozycje.</param>
/// <param name="Mode">Czy sklep chce najpierw zobaczyć propozycję, czy zapisu od razu.</param>
/// <param name="Left">Ile sprzętu czeka jeszcze na opis po tej partii.</param>
public sealed record GearTextBatch(IReadOnlyList<GearText> Items, AiWriteMode Mode, int Left);
public union GearTextResult(GearTextBatch, SaleRefused);

internal sealed record GearTextPayload
{
    public List<GearTextItem>? Items { get; init; }
}

internal sealed record GearTextItem
{
    public int No { get; init; }
    public string? Text { get; init; }
}

[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    NumberHandling = JsonNumberHandling.AllowReadingFromString)]
[JsonSerializable(typeof(GearTextPayload))]
internal sealed partial class GearTextJsonContext : JsonSerializerContext;

/// <summary>Pisze brakujące opisy sprzętu z tego, co sklep już o nim wie. Właściciel je sprawdza, a zapis da się cofnąć.</summary>
public sealed partial class GearTexts(
    IZiarno ziarno, ZiarnoAiAvailability availability, IDbContextFactory<ApplicationDbContext> factory, IAuditLogger audit, ILogger<GearTexts> logger)
{
    /// <summary>Krótszy opis nie pomaga ani klientowi, ani wyszukiwarce.</summary>
    public const int ShortText = 40;
    public const int MaxBatch = 20;
    private const int MaxLength = 700;

    private static readonly string Instructions = """
        Piszesz opisy sprzętu do katalogu wypożyczalni sportowej w Polsce. Czyta je osoba, która wybiera sprzęt na wyjazd.
        Dla każdej pozycji napisz 2 albo 3 zdania, razem od 120 do 350 znaków.

        - Zacznij od tego, co to jest i do jakiej jazdy, trasy albo osoby pasuje. Potem jedna praktyczna wskazówka przy wyborze.
        - Opieraj się na nazwie, kategorii, producencie, modelu i obecnym opisie. Jeśli dobrze znasz ten model, możesz napisać, dla kogo go zrobiono.
        - Nie dopisuj tego, czego nie ma w danych: rozmiaru, długości, rocznika, wagi, stanu, nagród ani tego, co jest w zestawie.
          Każda liczba w opisie musi występować w danych tej pozycji.
        - Bez ceny, bez nazwy wypożyczalni, bez wykrzykników i bez pustych pochwał w rodzaju „najwyższa jakość” albo „idealny wybór”.
        - Opisy mają się od siebie różnić także wtedy, gdy sprzęt jest podobny.

        Zwróć WYŁĄCZNIE JSON: {"items": [{"no": numer pozycji, "text": "opis"}]}.
        """ + "\n\n" + PolishStyle.GenderNeutral + "\n\n" + UntrustedData.Instructions;

    public bool IsAvailable => availability.IsConfigured;

    public async Task<GearTextResult> WriteAsync(Guid tenantId, AiActor actor, CancellationToken ct = default)
    {
        if (!availability.IsConfigured)
            return new SaleRefused("Asystent AI nie jest jeszcze włączony w tej aplikacji.");
        await using var db = await factory.CreateTenantDbContextAsync(tenantId, ct);
        var shop = await db.Tenants.AsNoTracking().Where(t => t.Id == tenantId).Select(t => new { t.IsDemo, t.AiWriteMode }).SingleOrDefaultAsync(ct);
        if (shop is null or { IsDemo: true })
            return new SaleRefused("W wersji demonstracyjnej asystent AI jest wyłączony.");

        var waiting = db.Products.AsNoTracking()
            .Where(p => p.TenantId == tenantId && p.IsActive && !p.Disabled && !p.IsDeleted && (p.Description == null || p.Description.Trim().Length < ShortText));
        var total = await waiting.CountAsync(ct);
        var gear = await waiting.OrderBy(p => p.Name).ThenBy(p => p.Id).Take(MaxBatch)
            .Select(p => new Gear(p.Id, p.Name, p.Category, p.Producer, p.Model, p.Description)).ToListAsync(ct);
        if (gear.Count == 0)
            return new SaleRefused("Cały sprzęt ma już opisy.");

        using var budget = LlmBudget.For(new BudgetSubject(tenantId.ToString("D"), actor.UserId?.ToString("D")));
        using var operation = AiOperationScope.Begin("gear-texts", version: "ziarno-50-v1");
        ExtractionResult<GearTextPayload> answer;
        try
        {
            answer = await ziarno.ExtractAsync<GearTextPayload>(
                [new AiChatMessage(ChatRole.System, Instructions), new AiChatMessage(ChatRole.User, UntrustedData.Wrap(List(gear), "sprzet"))],
                payload => Check(payload, gear), GearTextJsonContext.Default.Options, new ExtractionOptions
                {
                    Tasks = [SportRentalZiarnoConfiguration.ProductVisionTask, SportRentalZiarnoConfiguration.ProductVisionSecondOpinionTask],
                    ChatOptions = new ChatOptions { Temperature = null },
                    MaxOutputTokensAfterTruncation = 16_000
                }, ct);
        }
        catch (LlmException ex) when (ex.Kind == LlmErrorKind.BudgetExceeded)
        {
            return new SaleRefused(ZiarnoBudgetMessages.FormatPolishMessage(ex));
        }
        catch (LlmException ex)
        {
            logger.LogError(ex, "Błąd modelu przy pisaniu opisów sprzętu ({Kind})", ex.Kind);
            return new SaleRefused("Asystent AI chwilowo nie odpowiada. Spróbuj za chwilę.");
        }

        // Jedna zła pozycja nie przekreśla pozostałych. Ta bez dobrego opisu wróci w następnej partii.
        var items = Good(answer.Value, gear);
        if (items.Count == 0)
        {
            logger.LogWarning("Opisy sprzętu odrzucone: {Issues}", string.Join("; ", answer.Issues.Select(i => i.Message)));
            return new SaleRefused("Nie udało się przygotować dobrych opisów. Spróbuj ponownie.");
        }
        return new GearTextBatch(items, shop.AiWriteMode, total - items.Count);
    }

    /// <summary>Zapisuje opisy i wpis do cofnięcia razem. Zwraca liczbę zapisanych, a sprzęt opisany w międzyczasie ręcznie pomija.</summary>
    public async Task<int> SaveAsync(Guid tenantId, IReadOnlyList<GearText> texts, AiActor actor, CancellationToken ct = default)
    {
        await using var db = await factory.CreateTenantDbContextAsync(tenantId, ct);
        Guid[] ids = [.. texts.Select(t => t.ProductId)];
        // Blokada wierszy, żeby opis poprawiony ręcznie w tej samej chwili nie zginął.
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var products = await db.Products.FromSql($"SELECT * FROM \"Products\" WHERE \"Id\" = ANY({ids}) ORDER BY \"Id\" FOR UPDATE")
            .Where(p => p.TenantId == tenantId && !p.IsDeleted).ToDictionaryAsync(p => p.Id, ct);
        List<(Product Product, GearTextStep Step)> changes = [];
        foreach (var text in texts.DistinctBy(t => t.ProductId))
        {
            if (!products.TryGetValue(text.ProductId, out var product) || product.Description != text.Before || SaleOrders.Clean(text.Text, 5000) is not { } after)
                continue;
            changes.Add((product, new(product.Id, product.Description, after)));
            (product.Description, product.UpdatedAtUtc) = (after, DateTime.UtcNow);
        }
        if (changes.Count == 0)
            return 0;

        var names = string.Join(", ", changes.Take(3).Select(c => c.Product.Name));
        var change = AiChanges.Add(db, tenantId, actor, $"Opisy sprzętu: {names}{(changes.Count > 3 ? $" i jeszcze {changes.Count - 3}" : null)}", changes.Select(c => c.Step));
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        await audit.LogTenantActionAsync(tenantId, "AiWrite.GearTexts", nameof(AiChange), change.Id, change.Summary, actor.UserId, actor.Name, cancellationToken: ct);
        return changes.Count;
    }

    internal sealed record Gear(Guid Id, string Name, string? Category, string? Producer, string? Model, string? Description)
    {
        public string Facts => string.Join(" | ", new[] { Name, Category, Producer, Model, Description }.Where(f => !string.IsNullOrWhiteSpace(f)).Select(f => f!.Trim()));
    }

    private static string List(IReadOnlyList<Gear> gear) => string.Join('\n', gear.Select((g, i) => $"{i + 1}. {g.Facts.ReplaceLineEndings(" ")}"));

    internal static IReadOnlyList<ExtractionIssue> Check(GearTextPayload payload, IReadOnlyList<Gear> gear) =>
        [.. gear.Select((g, i) => Problem(payload.Items?.Find(item => item.No == i + 1)?.Text, g) is { } problem
            ? new ExtractionIssue("items", $"Pozycja {i + 1}: {problem}", IssueLevel.Error) : null).OfType<ExtractionIssue>()];

    internal static IReadOnlyList<GearText> Good(GearTextPayload? payload, IReadOnlyList<Gear> gear) =>
        [.. gear.Select((g, i) => (Gear: g, Text: payload?.Items?.Find(item => item.No == i + 1)?.Text?.Trim()))
            .Where(pair => Problem(pair.Text, pair.Gear) is null).Select(pair => new GearText(pair.Gear.Id, pair.Gear.Name, pair.Gear.Description, pair.Text!))];

    /// <summary>Liczby są najczęstszym zmyśleniem: rozmiar, rocznik, waga. Przepuszczamy tylko te, które sklep sam podał.</summary>
    private static string? Problem(string? text, Gear gear)
    {
        if (text?.Trim() is not { Length: >= 60 and <= MaxLength } written)
            return "opis ma mieć od 120 do 350 znaków.";
        var known = Numbers().Matches(gear.Facts).Select(m => m.Value.Replace(',', '.')).ToHashSet();
        return Numbers().Matches(written).Select(m => m.Value.Replace(',', '.')).FirstOrDefault(n => !known.Contains(n)) is { } invented
            ? $"liczby {invented} nie ma w danych tej pozycji."
            : null;
    }

    [GeneratedRegex(@"\d+(?:[.,]\d+)?")]
    private static partial Regex Numbers();
}
