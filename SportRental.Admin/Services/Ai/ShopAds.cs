using System.Globalization;
using System.Text;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using SportRental.Admin.Services.Sales;
using SportRental.Admin.Services.Visibility;
using SportRental.Infrastructure.Data;
using SportRental.Shared.Formatting;
using Ziarno;
using Ziarno.Extraction;

namespace SportRental.Admin.Services.Ai;

public sealed record ChatAd(string? Title, string? Text);

/// <param name="Chat">Gotowe reklamy do ChatGPT.</param>
/// <param name="Moments">Opis rozmów, przy których reklama ma się pokazać. OpenAI nazywa je „context hints”.</param>
/// <param name="Headlines">Nagłówki do elastycznej reklamy Google.</param>
/// <param name="Descriptions">Opisy do elastycznej reklamy Google.</param>
public sealed record ShopAdTexts(IReadOnlyList<ChatAd> Chat, IReadOnlyList<string> Moments, IReadOnlyList<string> Headlines, IReadOnlyList<string> Descriptions);
public union ShopAdResult(ShopAdTexts, SaleRefused);

internal sealed record ShopAdPayload
{
    public List<ChatAd>? Chatgpt { get; init; }
    public List<string>? Moments { get; init; }
    public List<string>? Headlines { get; init; }
    public List<string>? Descriptions { get; init; }
}

[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(ShopAdPayload))]
internal sealed partial class ShopAdJsonContext : JsonSerializerContext;

/// <summary>
/// Pisze teksty reklam z prawdziwej oferty sklepu. Niczego nie publikuje ani nie zapisuje: właściciel wkleja je na własnym koncie reklamowym.
/// </summary>
public sealed partial class ShopAds(
    IZiarno ziarno, ZiarnoAiAvailability availability, PublicShops shops, IDbContextFactory<ApplicationDbContext> factory, ILogger<ShopAds> logger)
{
    // Limity z pomocy OpenAI (artykuł 20001207) i Google Ads (7684791), sprawdzone 1 stycznia 2027.
    internal const int ChatTitle = 50, ChatText = 100, GoogleHeadline = 30, GoogleDescription = 90, Moment = 140;
    private const int MinChat = 2, MinMoments = 3, MinHeadlines = 5, MinDescriptions = 2;

    private const string Instructions = """
        Piszesz teksty reklam dla wypożyczalni sprzętu sportowego w Polsce. Właściciel wklei je do ChatGPT Ads i Google Ads.

        Przygotuj:
        - chatgpt: 3 różne reklamy. title do 50 znaków, najlepiej 16–30. text do 100 znaków, najlepiej 40–80. Jedna konkretna korzyść na reklamę.
        - moments: 5 zdań o rozmowach, przy których reklama pasuje, każde do 120 znaków,
          np. „Ktoś planuje rodzinny weekend na nartach i nie ma własnego sprzętu”.
        - headlines: 10 nagłówków do Google, każdy do 30 znaków razem ze spacjami. Google łączy je dowolnie, więc każdy ma być zrozumiały osobno.
        - descriptions: 4 opisy do Google, każdy do 90 znaków razem ze spacjami.

        Zasady:
        - Pisz tylko o tym, co jest w danych sklepu. Nie obiecuj dowozu, serwisu, rabatu, rezerwacji bez zaliczki ani niczego gratis, jeśli tego tam nie ma.
        - Każda liczba musi występować w danych. Cenę podawaj z jednostką, np. „od 40 zł za dzień”, i tylko przy kategorii, której dotyczy.
        - Jeśli znasz miasto, wpisz je w poprawnej formie w co najmniej 3 nagłówkach.
        - Bez wykrzykników, wersalików, emotikon, numeru telefonu i porównań z innymi. Bez słów „najlepszy”, „najtańszy”, „gwarancja” i „nr 1”.
        - Zwracaj się na „Ty”, prosto i rzeczowo.

        Zwróć WYŁĄCZNIE JSON:
        {"chatgpt": [{"title": "", "text": ""}], "moments": [""], "headlines": [""], "descriptions": [""]}
        """;

    public bool IsAvailable => availability.IsConfigured;

    public async Task<ShopAdResult> WriteAsync(Guid tenantId, AiActor actor, CancellationToken ct = default)
    {
        if (!availability.IsConfigured)
            return new SaleRefused("Asystent AI nie jest jeszcze włączony w tej aplikacji.");
        await using (var db = await factory.CreateTenantDbContextAsync(tenantId, ct))
            if (await db.Tenants.AsNoTracking().Where(t => t.Id == tenantId).Select(t => (bool?)t.IsDemo).SingleOrDefaultAsync(ct) is not false)
                return new SaleRefused("W wersji demonstracyjnej asystent AI jest wyłączony.");
        if (await shops.ReadNowAsync(tenantId, ct) is not { } shop || Facts(shop) is not { } facts)
            return new SaleRefused("Najpierw dodaj sprzęt albo towary z cenami. Z nich powstają teksty reklam.");

        var answer = await ziarno.AskAsync("shop-ads", Instructions, facts, "sklep", (ShopAdPayload payload) => Check(payload, facts),
            ShopAdJsonContext.Default.Options, tenantId, actor, logger, ct);
        if (answer.Refused is { } refused)
            return refused;
        return Good(answer.Value, facts) is { } texts ? texts
            : new SaleRefused("Nie udało się przygotować dobrych tekstów. Spróbuj ponownie.");
    }

    /// <summary>Wszystko, na co reklama może się powołać. Null, gdy sklep nie ma jeszcze czego reklamować.</summary>
    internal static string? Facts(PublicShop shop)
    {
        var priced = shop.Gear.Where(item => item.Price > 0m).ToList();
        if (priced.Count == 0 && shop.Goods.Count == 0)
            return null;
        var text = new StringBuilder().AppendLine($"Nazwa: {shop.Name}");
        Line("Miasto", shop.City);
        Line("Województwo", shop.Region);
        Line("O wypożyczalni", shop.Description);
        Line("Godziny otwarcia", shop.WeekText);
        if (shop.ReviewCount >= 3)
            Line("Średnia ocena klientów", $"{shop.ReviewAverage.ToString("0.0", CultureInfo.GetCultureInfo("pl-PL"))} na 10, opinie: {shop.ReviewCount}");
        if (priced.Count > 0)
        {
            text.AppendLine("Do wypożyczenia:");
            foreach (var group in priced.GroupBy(item => item.Category ?? "Inny sprzęt", StringComparer.CurrentCultureIgnoreCase).OrderByDescending(g => g.Count()).Take(12))
                text.AppendLine($"- {group.Key}: od {group.Min(item => item.Price).PlnCompact()} za dzień, np. {string.Join(", ", group.Select(item => item.Name).Distinct().Take(4))}");
        }
        if (shop.Goods.Count > 0)
        {
            text.AppendLine($"Na sprzedaż, {(shop.ShippingPrice is { } shipping ? $"odbiór na miejscu albo wysyłka za {shipping.PlnCompact()}" : "tylko odbiór na miejscu")}:");
            foreach (var item in shop.Goods.Take(10))
                text.AppendLine($"- {item.Name}: {item.Price.PlnCompact()}");
        }
        return text.ToString();

        void Line(string label, string? value)
        {
            if (!string.IsNullOrWhiteSpace(value))
                text.AppendLine($"{label}: {value.ReplaceLineEndings(" ")}");
        }
    }

    internal static IReadOnlyList<ExtractionIssue> Check(ShopAdPayload payload, string facts)
    {
        var known = Values(facts);
        List<string?> problems =
        [
            .. (payload.Chatgpt ?? []).SelectMany(ad => new[] { Problem(ad?.Title, ChatTitle, known), Problem(ad?.Text, ChatText, known) }),
            .. (payload.Moments ?? []).Select(text => Problem(text, Moment, known)),
            .. (payload.Headlines ?? []).Select(text => Problem(text, GoogleHeadline, known)),
            .. (payload.Descriptions ?? []).Select(text => Problem(text, GoogleDescription, known)),
            Good(payload, facts) is null ? "za mało poprawnych tekstów: potrzebne 3 reklamy do ChatGPT, 5 zdań o rozmowach, 10 nagłówków i 4 opisy." : null
        ];
        return [.. problems.OfType<string>().Distinct().Select(problem => new ExtractionIssue("texts", problem, IssueLevel.Error))];
    }

    /// <summary>Zostawia tylko teksty, które da się wkleić bez poprawek. Null, gdy nie wystarczy ich na reklamę.</summary>
    internal static ShopAdTexts? Good(ShopAdPayload? payload, string facts)
    {
        var known = Values(facts);
        var chat = (payload?.Chatgpt ?? []).Where(ad => Problem(ad?.Title, ChatTitle, known) is null && Problem(ad?.Text, ChatText, known) is null)
            .Select(ad => new ChatAd(ad.Title!.Trim(), ad.Text!.Trim())).ToList();
        var texts = new ShopAdTexts(chat, Keep(payload?.Moments, Moment), Keep(payload?.Headlines, GoogleHeadline), Keep(payload?.Descriptions, GoogleDescription));
        return texts is { Chat.Count: >= MinChat, Moments.Count: >= MinMoments, Headlines.Count: >= MinHeadlines, Descriptions.Count: >= MinDescriptions } ? texts : null;

        IReadOnlyList<string> Keep(List<string>? all, int limit) =>
            [.. (all ?? []).Where(text => Problem(text, limit, known) is null).Select(text => text.Trim()).Distinct(StringComparer.CurrentCultureIgnoreCase)];
    }

    /// <summary>Platformy odrzucają zbyt długie i krzykliwe teksty, a zmyślona cena w reklamie to już kłopot właściciela.</summary>
    private static string? Problem(string? text, int limit, HashSet<decimal> known)
    {
        if (text?.Trim() is not { Length: > 0 } written)
            return "pusty tekst.";
        if (written.Length > limit)
            return $"„{written}” ma {written.Length} znaków, a limit to {limit}.";
        if (Forbidden().Match(written) is { Success: true } word)
            return $"„{written}” zawiera niedozwolone „{word.Value}”.";
        return Found(written).FirstOrDefault(number => !known.Contains(Value(number))) is { } invented
            ? $"liczby {invented.Value} nie ma w danych sklepu („{written}”)."
            : null;
    }

    private static HashSet<decimal> Values(string text) => [.. Found(text).Select(Value)];
    /// <summary>„1 200 zł” i „1200 zł” to ta sama liczba.</summary>
    private static IEnumerable<Match> Found(string text) => Numbers().Matches(ThousandGap().Replace(text, ""));
    private static decimal Value(Match number) => decimal.Parse(number.Value.Replace(',', '.'), CultureInfo.InvariantCulture);

    [GeneratedRegex(@"\d{1,12}(?:[.,]\d{1,4})?")]
    private static partial Regex Numbers();

    [GeneratedRegex(@"(?<=\d)[ \u00A0\u202F](?=\d{3}(?!\d))")]
    private static partial Regex ThousandGap();

    [GeneratedRegex(@"!|\bnajlepsz\w*|\bnajta[nń]sz\w*|\bgwarancj\w*|\bgwarantuj\w*|\bgratis\b|\bza darmo\b|\bnr 1\b", RegexOptions.IgnoreCase)]
    private static partial Regex Forbidden();
}
