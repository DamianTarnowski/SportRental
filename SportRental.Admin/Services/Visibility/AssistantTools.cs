using System.ComponentModel;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using SportRental.Admin.Api;
using SportRental.Admin.Data;
using SportRental.Infrastructure.Data;
using SportRental.Shared.Services;
using SportRental.Shared.Time;

namespace SportRental.Admin.Services.Visibility;

/// <summary>Sprzęt dla asystenta. Pola o dostępności są puste, dopóki rozmówca nie poda terminu.</summary>
public sealed record GearOffer(string Name, string? Category, string Shop, string? City, decimal? PricePerDay, decimal? PricePerHour,
    bool? Available, int? FreeUnits, decimal? PriceForPeriod, string? Note, string Url);
public sealed record FoundGear(int Total, IReadOnlyList<GearOffer> Items, string? Hint);
public sealed record GoodsOffer(string Name, string? Producer, string Shop, string? City, decimal Price, int InStock, decimal? ShippingPrice, string Url);
public sealed record FoundGoods(int Total, IReadOnlyList<GoodsOffer> Items, string? Hint);
public sealed record ShopSummary(string Name, string? City, string? Address, int Gear, int Goods, decimal? PricePerDayFrom, string Url);
public sealed record FoundShops(IReadOnlyList<ShopSummary> Items, string? Hint);
public sealed record GearPrice(string Name, string? Category, decimal? PricePerDay, decimal? PricePerHour);
public sealed record GoodsPrice(string Name, string? Category, decimal Price);
public sealed record ShopDetails(string Name, string? Address, string? Phone, string? Description, string? OpeningHours, string? OpenNow,
    int Reviews, double? Rating, IReadOnlyList<GearPrice> Gear, IReadOnlyList<GoodsPrice> Goods, string Url);

/// <summary>
/// Publiczny serwer MCP: ChatGPT, Claude i inni asystenci szukają w nim sprzętu na termin. Tylko czyta i zna wyłącznie sklepy,
/// których właściciel włączył widoczność. Rezerwację i płatność robi człowiek na stronie z linku.
/// </summary>
[McpServerToolType]
internal sealed class AssistantTools(
    IDbContextFactory<ApplicationDbContext> factory, PublicShops shops, IHttpContextAccessor http, IConfiguration configuration, IHostEnvironment environment)
{
    internal const string Instructions = """
        RentSpot to katalog polskich wypożyczalni sprzętu sportowego i turystycznego. Ceny są w złotych brutto, a godziny w czasie polskim.
        Narzędzia tylko czytają ofertę. Rezerwację i płatność robi użytkownik na stronie z pola url, więc zawsze podaj ten link.
        Nie obiecuj dostępności bez podanego terminu i nie dopowiadaj cech sprzętu, których nie ma w odpowiedzi.
        """;
    private const int MaxItems = 20;
    private const int MaxLines = 60;

    private HttpContext Context => http.HttpContext ?? throw new InvalidOperationException("Narzędzie działa tylko w żądaniu HTTP.");
    private string BaseUrl => Endpoints.ResolvePublicSeoBaseUrl(Context, configuration, environment).BaseUrl;

    [McpServerTool(Name = "find_gear", Title = "Szukaj sprzętu do wypożyczenia", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Szuka sprzętu do wypożyczenia w polskich wypożyczalniach: nart, rowerów, kajaków, desek SUP i innych. Z terminem podaje wolne sztuki i cenę za cały okres.")]
    public async Task<FoundGear> FindGearAsync(
        [Description("Czego szukać, po polsku i w mianowniku, np. „narty”, „rower elektryczny”, „kajak”.")] string? query = null,
        [Description("Miasto odbioru w mianowniku, np. „Kraków”.")] string? city = null,
        [Description("Odbiór w czasie polskim, format RRRR-MM-DDTGG:MM, np. 2027-02-14T10:00.")] string? pickup = null,
        [Description("Zwrot w czasie polskim, format RRRR-MM-DDTGG:MM.")] string? returnAt = null,
        [Description("Najwyższa cena za dzień w złotych.")] decimal? maxPricePerDay = null,
        [Description("Ile wyników zwrócić, od 1 do 20.")] int limit = 10,
        CancellationToken ct = default)
    {
        Check(query);
        Check(city);
        return await Endpoints.FindGearAsync(Context.Request, factory, BaseUrl, query, city, maxPricePerDay, Period(pickup, returnAt),
            Math.Clamp(limit, 1, MaxItems), ct);
    }

    [McpServerTool(Name = "find_goods", Title = "Szukaj towarów do kupienia", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Szuka rzeczy na sprzedaż w wypożyczalniach, np. wosków, smarów i akcesoriów. Podaje cenę, stan i koszt wysyłki.")]
    public async Task<FoundGoods> FindGoodsAsync(
        [Description("Nazwa, rodzaj albo producent, np. „wosk”.")] string? query = null,
        [Description("Ile wyników zwrócić, od 1 do 20.")] int limit = 10,
        CancellationToken ct = default)
    {
        Check(query);
        return await Endpoints.FindGoodsAsync(factory, BaseUrl, query, Math.Clamp(limit, 1, MaxItems), ct);
    }

    [McpServerTool(Name = "find_shops", Title = "Lista wypożyczalni", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Pokazuje wypożyczalnie, opcjonalnie w jednym mieście lub województwie, z liczbą sprzętu i najniższą ceną za dzień.")]
    public async Task<FoundShops> FindShopsAsync(
        [Description("Miasto albo województwo w mianowniku, np. „Zakopane” lub „małopolskie”.")] string? place = null,
        CancellationToken ct = default)
    {
        Check(place);
        var all = await shops.ListAsync(ct);
        var found = string.IsNullOrWhiteSpace(place) ? all
            : [.. all.Where(shop => Same(shop.City, place) || Same(shop.Region, place))];
        return new([.. found.Take(MaxLines).Select(shop => new ShopSummary(shop.Name, shop.City, shop.Place, shop.Gear, shop.Goods, shop.From, $"{BaseUrl}/{shop.Path}"))],
            found.Count > 0 ? null : all.Count == 0 ? "Żadna wypożyczalnia nie ma jeszcze oferty w tym katalogu."
                : $"Tu nie ma wypożyczalni. Są w miastach: {string.Join(", ", all.Select(shop => shop.City).Distinct().Take(40))}.");
    }

    [McpServerTool(Name = "get_shop", Title = "Szczegóły wypożyczalni", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Podaje adres, telefon, godziny otwarcia, opinie i cennik jednej wypożyczalni.")]
    public async Task<ShopDetails> GetShopAsync(
        [Description("Adres strony wypożyczalni z pola url narzędzia find_shops.")] string url, CancellationToken ct = default)
    {
        Check(url);
        var slug = (url ?? "").Split('?', '#')[0].TrimEnd('/').Split('/')[^1];
        if (await shops.FindAsync(slug, ct) is not { SearchVisible: true } shop || SampleCatalog.IsSample(shop.Id))
            throw new McpException("Nie ma takiej wypożyczalni. Podaj pole url z narzędzia find_shops.");
        return new(shop.Name, shop.PlaceText, shop.Phone, shop.Description, shop.WeekText, shop.StateAt(PolishRentalTime.NowLocal)?.Text,
            shop.ReviewCount, shop.ReviewCount > 0 ? shop.ReviewAverage : null,
            [.. shop.Gear.Take(MaxLines).Select(item => new GearPrice(item.Name, item.Category, item.Price > 0m ? item.Price : null, item.HourlyPrice))],
            [.. shop.Goods.Take(MaxLines).Select(item => new GoodsPrice(item.Name, item.Category, item.Price))], $"{BaseUrl}/{shop.Path}");
    }

    private static bool Same(string? place, string wanted) => place is not null && PolishSearch.Plain(place.Trim()) == PolishSearch.Plain(wanted.Trim());

    private static void Check(string? text)
    {
        if (text is { Length: > 200 })
            throw new McpException("Zapytanie jest za długie. Użyj najwyżej 200 znaków.");
        if (text?.Contains('\0') == true)
            throw new McpException("W zapytaniu jest niedozwolony znak.");
    }

    private static RentalPeriod? Period(string? pickup, string? returnAt)
    {
        if (string.IsNullOrWhiteSpace(pickup) && string.IsNullOrWhiteSpace(returnAt))
            return null;
        if (RentalPeriod.ParseInput(pickup?.Trim()) is not { } from || RentalPeriod.ParseInput(returnAt?.Trim()) is not { } until)
            throw new McpException("Podaj odbiór i zwrot w formacie RRRR-MM-DDTGG:MM, np. 2027-02-14T10:00.");
        var result = RentalPeriod.ForBooking(from, until, DateTime.UtcNow);
        return result is RentalPeriod period ? period
            : throw new McpException(result is RentalPeriodError problem ? problem.Message : "Podaj poprawny termin.");
    }
}
