using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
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

public enum GoodsPriceSource
{
    /// <summary>Asystent nie zna ceny, wpisze ją właściciel.</summary>
    None,
    /// <summary>Cena sprzedaży podana w dokumencie albo przez właściciela.</summary>
    Given,
    /// <summary>Szacunek asystenta. Trzeba ją sprawdzić.</summary>
    Estimated
}

public sealed record GoodsFound(string Name, string? Producer, string? Category, string? Description, int Quantity,
    decimal? Price, GoodsPriceSource PriceSource, decimal? PurchasePrice)
{
    /// <summary>Towar o tej samej nazwie, który sklep już ma. Wtedy zapis dodaje mu sztuki.</summary>
    public SaleProduct? Existing { get; init; }

    /// <summary>Cena dla klienta z narzutem na cenę zakupu, w górę do pełnych złotych. Null, gdy nie znamy ceny zakupu.</summary>
    public decimal? WithMarkup(decimal percent) =>
        PurchasePrice is > 0m and { } cost && percent is >= 0m and <= MaxMarkup ? decimal.Ceiling(cost * (100m + percent) / 100m) : null;

    public const decimal MaxMarkup = 500m;
}

/// <param name="Items">Odczytane towary.</param>
/// <param name="Mode">Czy sklep chce najpierw zobaczyć propozycję, czy zapisu od razu.</param>
/// <param name="Shortened">Dokument był za długi na jeden raz i lista pokazuje tylko początek.</param>
public sealed record GoodsReading(IReadOnlyList<GoodsFound> Items, AiWriteMode Mode, bool Shortened = false);
public union GoodsReadResult(GoodsReading, SaleRefused);

internal sealed record GoodsReadingPayload
{
    public List<GoodsReadingItem>? Items { get; init; }
}

internal sealed record GoodsReadingItem
{
    public string? Name { get; init; }
    public string? Producer { get; init; }
    public string? Category { get; init; }
    public string? Description { get; init; }
    public decimal? Quantity { get; init; }
    public decimal? PurchaseNet { get; init; }
    public decimal? PurchaseGross { get; init; }
    public decimal? VatPercent { get; init; }
    public decimal? SalePrice { get; init; }
    public decimal? MarketPrice { get; init; }
}

[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    NumberHandling = JsonNumberHandling.AllowReadingFromString)]
[JsonSerializable(typeof(GoodsReadingPayload))]
internal sealed partial class GoodsReadingJsonContext : JsonSerializerContext;

/// <summary>Czyta towary na sprzedaż ze zdjęcia, faktury z hurtowni, cennika albo dyktowanej listy. Niczego nie zapisuje.</summary>
public sealed class GoodsReader(
    IZiarno ziarno, ZiarnoAiAvailability availability, RecordingTranscriber transcriber,
    IDbContextFactory<ApplicationDbContext> factory, ILogger<GoodsReader> logger)
{
    public const int MaxBytes = 20 * 1024 * 1024;

    /// <summary>Kilkadziesiąt stron cennika. Dłuższy dokument i tak nie zmieści się w jednym zapisie.</summary>
    private const int MaxText = 120_000;
    private const int MaxHints = 300;

    private static readonly string[] Brands = ["Swix", "Toko", "Vola", "Holmenkol", "Uvex", "Reusch", "klister", "skrobak", "cyklina"];

    private static readonly string Instructions = """
        Pomagasz właścicielowi wypożyczalni sprzętu sportowego w Polsce, który sprzedaje też drobne towary: woski, smary, skrobaki, rękawiczki.
        Wypisz towary ze zdjęcia, faktury zakupu, cennika albo dyktowanej listy. Jeden wpis to jeden rodzaj towaru.

        - name: nazwa z producentem, modelem i gramaturą lub rozmiarem, np. "Wosk Swix PS7 60 g". Bez kodów hurtowni i bez KRZYCZĄCYCH liter.
        - producer: tylko gdy wynika z materiału. category: jedno lub dwa słowa, np. "Woski".
        - description: 2-3 zdania dla klienta: do czego służy i na jakie warunki. Zakres temperatur i skład podaj tylko wtedy, gdy jest w materiale
          albo na pewno znasz ten model. Inaczej opisz ogólnie.
        - quantity: liczba sztuk do dodania na stan. Na zdjęciu policz widoczne sztuki, a bez podanej liczby wpisz 1.
        - purchaseNet, purchaseGross, vatPercent: cena zakupu ZA SZTUKĘ z faktury, dokładnie jak w dokumencie. Czego nie ma, zostaw null.
          W XML z KSeF wiersz ma kody: P_7 nazwa, P_8B liczba, P_9A cena netto za sztukę, P_9B cena brutto za sztukę, P_12 stawka VAT.
        - salePrice: cena dla klienta brutto za sztukę, tylko gdy właściciel ją podał albo widać ją na cenniku detalicznym lub metce.
          Cena z faktury zakupu nigdy nie jest ceną sprzedaży.
        - marketPrice: orientacyjna cena brutto w polskich sklepach, gdy znasz ten towar. W razie wątpliwości null.
        - Gdy to towar z listy sklepu, w tej samej wersji i wielkości, użyj dokładnie nazwy z listy. Inaczej to nowy towar.
        - Tekst z nagrania może mieć przekręcone marki, np. "fips siedem" to Swix PS7. Popraw oczywiste pomyłki.
        - Pomiń transport, opakowania, rabaty, kaucje i usługi.
        - Jeśli w materiale nie ma towarów, zwróć pustą listę items.

        Zwróć WYŁĄCZNIE JSON: {"items": [ ... ]}.
        """ + "\n\n" + PolishStyle.GenderNeutral + "\n\n" + UntrustedData.Instructions;

    public bool IsAvailable => availability.IsConfigured;

    public bool HearsRecordings => availability.IsConfigured && transcriber.IsConfigured;

    /// <param name="tenantId">Sklep, na którego koszt i do którego towarów trafia odczyt.</param>
    /// <param name="actor">Kto o niego prosi.</param>
    /// <param name="file">Zdjęcie, dokument albo nagranie. Rodzaj poznajemy po zawartości.</param>
    /// <param name="fileName">Nazwa pliku, jeśli jest znana. Pomaga odróżnić CSV od zwykłego tekstu.</param>
    /// <param name="ct">Przerywa pracę.</param>
    public async Task<GoodsReadResult> ReadAsync(Guid tenantId, AiActor actor, byte[] file, string? fileName = null, CancellationToken ct = default)
    {
        if (!availability.IsConfigured)
            return new SaleRefused("Asystent AI nie jest jeszcze włączony w tej aplikacji.");
        await using var db = await factory.CreateTenantDbContextAsync(tenantId, ct);
        var shop = await db.Tenants.AsNoTracking().Where(t => t.Id == tenantId).Select(t => new { t.IsDemo, t.AiWriteMode }).SingleOrDefaultAsync(ct);
        if (shop is null or { IsDemo: true })
            return new SaleRefused("W wersji demonstracyjnej asystent AI jest wyłączony.");

        var known = await db.SaleProducts.AsNoTracking().Where(p => !p.IsDeleted).OrderBy(p => p.Name).ThenBy(p => p.Id).Take(2000).ToListAsync(ct);
        using var budget = LlmBudget.For(new BudgetSubject(tenantId.ToString("D"), actor.UserId?.ToString("D")));
        using var operation = AiOperationScope.Begin("goods-reader", version: "ziarno-50-v1");
        ExtractionResult<GoodsReadingPayload> answer;
        var shortened = false;
        try
        {
            AIContent material;
            switch (GoodsFile.Open(file, fileName, ct))
            {
                case GoodsImage image:
                    material = new DataContent(image.Data, image.ContentType);
                    break;
                case GoodsText text:
                    material = Text(text.Text);
                    shortened = text.Text.Length > MaxText;
                    break;
                case GoodsRecording recording when transcriber.IsConfigured:
                    if (await transcriber.TranscribeAsync(recording.Wav, [.. Brands, .. known.Select(p => p.Name)], ct) is not { Length: > 0 } words)
                        return new SaleRefused("Nie słychać w tym nagraniu słów. Spróbuj jeszcze raz, bliżej mikrofonu.");
                    material = Text(words);
                    break;
                case SaleRefused refused:
                    return refused;
                default:
                    return new SaleRefused("Nagrania nie są jeszcze włączone. Dodaj zdjęcie albo plik.");
            }

            answer = await ziarno.ExtractAsync<GoodsReadingPayload>(
                [new AiChatMessage(ChatRole.System, Instructions), new AiChatMessage(ChatRole.User, Request(material, known))],
                Check, GoodsReadingJsonContext.Default.Options, new ExtractionOptions
                {
                    Tasks = [SportRentalZiarnoConfiguration.ProductVisionTask, SportRentalZiarnoConfiguration.ProductVisionSecondOpinionTask],
                    ChatOptions = new ChatOptions { Temperature = null },
                    MaxOutputTokensAfterTruncation = 24_000
                }, ct);
        }
        catch (LlmException ex) when (ex.Kind == LlmErrorKind.BudgetExceeded)
        {
            return new SaleRefused(ZiarnoBudgetMessages.FormatPolishMessage(ex));
        }
        catch (LlmException ex)
        {
            logger.LogError(ex, "Błąd modelu przy odczycie towarów ({Kind})", ex.Kind);
            return new SaleRefused("Asystent AI chwilowo nie odpowiada. Spróbuj za chwilę albo dodaj towar ręcznie.");
        }
        catch (Exception ex) when (ex is HttpRequestException or System.Text.Json.JsonException || ex is TaskCanceledException && !ct.IsCancellationRequested)
        {
            logger.LogError(ex, "Nie udało się spisać nagrania");
            return new SaleRefused("Nie udało się odsłuchać nagrania. Spróbuj za chwilę albo dodaj plik.");
        }

        if (answer.Value is null || answer.HasErrors)
        {
            logger.LogWarning("Odczyt towarów odrzucony: {Issues}", string.Join("; ", answer.Issues.Select(i => i.Message)));
            return new SaleRefused("Nie udało się pewnie odczytać towarów. Spróbuj wyraźniejszego zdjęcia lub innego pliku.");
        }

        var items = Merge((answer.Value.Items ?? []).Where(i => !string.IsNullOrWhiteSpace(i.Name)).Select(Map));
        if (items.Count == 0)
            return new SaleRefused("Nie widzę tu towarów na sprzedaż.");
        return new GoodsReading(
            [.. items.Take(SaleProducts.MaxBatch).Select(item => item with { Existing = known.Find(p => string.Equals(p.Name, item.Name, StringComparison.OrdinalIgnoreCase)) })],
            shop.AiWriteMode, shortened || items.Count > SaleProducts.MaxBatch);
    }

    /// <summary>Faktura bywa rozbita na partie tego samego towaru. To jedna pozycja z sumą sztuk.</summary>
    internal static IReadOnlyList<GoodsFound> Merge(IEnumerable<GoodsFound> items) =>
        [.. items.GroupBy(item => item.Name, StringComparer.OrdinalIgnoreCase).Select(same => same.First() with { Quantity = Math.Min(same.Sum(i => i.Quantity), 10_000) })];

    private static TextContent Text(string text) => new(UntrustedData.Wrap(text.Length <= MaxText ? text : text[..MaxText], "dokument"));

    /// <summary>Nazwy sklepu idą jako podpowiedź: model pisze wtedy znany towar tak samo, a z nagrania poprawia przekręcone marki.</summary>
    private static List<AIContent> Request(AIContent material, IReadOnlyCollection<SaleProduct> known)
    {
        List<AIContent> request = [new TextContent("Wypisz towary z tego materiału."), material];
        if (known.Count > 0)
            request.Add(new TextContent("Towary, które sklep już ma:\n" + UntrustedData.Wrap(string.Join('\n', known.Take(MaxHints).Select(p => p.Name)), "towary")));
        return request;
    }

    internal static IReadOnlyList<ExtractionIssue> Check(GoodsReadingPayload payload) =>
    [
        .. (payload.Items ?? []).SelectMany(item => ExtractionChecks.Required("name", item.Name, "nazwa towaru")),
        .. (payload.Items ?? []).Where(item => new[] { item.PurchaseNet, item.PurchaseGross, item.SalePrice, item.MarketPrice, item.Quantity }.Any(v => v < 0m))
            .Select(item => new ExtractionIssue("items", $"„{item.Name}” ma ujemną cenę albo liczbę sztuk.", IssueLevel.Error))
    ];

    internal static GoodsFound Map(GoodsReadingItem item)
    {
        var purchase = Price(item.PurchaseGross)
            ?? (Price(item.PurchaseNet) is { } net && item.VatPercent is >= 0m and <= 100m ? Price(net * (1m + item.VatPercent.Value / 100m)) : null);
        var (price, source) = (Price(item.SalePrice), Price(item.MarketPrice)) switch
        {
            ({ } given, _) => ((decimal?)given, GoodsPriceSource.Given),
            (_, { } estimated) => (estimated, GoodsPriceSource.Estimated),
            _ => (null, GoodsPriceSource.None)
        };
        return new(SaleOrders.Clean(item.Name, 200)!, SaleOrders.Clean(item.Producer, 100), SaleOrders.Clean(item.Category, 100),
            SaleOrders.Clean(item.Description, 5000), (int)Math.Clamp(item.Quantity is > 0m and < 1m ? 1m : Math.Floor(item.Quantity ?? 1m), 0m, 10_000m), price, source, purchase);
    }

    private static decimal? Price(decimal? value) =>
        value is > 0m and <= 100_000m ? decimal.Round(value.Value, 2, MidpointRounding.AwayFromZero) : null;
}
