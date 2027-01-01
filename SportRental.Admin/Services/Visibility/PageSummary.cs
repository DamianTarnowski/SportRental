using System.Globalization;
using System.Text.Json.Nodes;
using SportRental.Shared.Services;

namespace SportRental.Admin.Services.Visibility;

/// <summary>To, co o stronie czyta wyszukiwarka: opis, obrazek, adres główny i dane schema.org.</summary>
public sealed record PageSummary
{
    public required string Path { get; init; }
    public string? Title { get; init; }
    public string? Description { get; init; }
    public string? ImageUrl { get; init; }
    public bool Hidden { get; init; }
    public bool Missing { get; init; }
    public Guid? ShopId { get; init; }
    public IReadOnlyList<JsonObject> Data { get; init; } = [];
}

/// <summary>Opisuje publiczną stronę na podstawie adresu. Strony panelu i konta nie mają opisu.</summary>
public sealed class PageSummaries(PublicShops shops)
{
    private const int DescriptionLength = 160;
    private static readonly CultureInfo Polish = CultureInfo.GetCultureInfo("pl-PL");

    public async Task<PageSummary?> ForAsync(string path, string site, CancellationToken ct = default)
    {
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        // Routing nie patrzy na wielkość liter, więc „/Products/…” to ta sama strona i te same zasady widoczności.
        if (parts.Length > 0)
            parts[0] = parts[0].ToLowerInvariant();
        switch (parts)
        {
            case []:
                return new()
                {
                    Path = "/", Title = "RentSpot — system dla wypożyczalni sprzętu sportowego", Data = [StructuredData.Platform(site)],
                    Description = "Panel wypożyczalni sprzętu sportowego. Prowadź kalendarz rezerwacji, wydawaj sprzęt, rozliczaj zwroty i wystawiaj faktury. Wypróbuj demo RentSpot."
                };
            case ["home"]:
                return new()
                {
                    Path = "/home", Title = "RentSpot — wypożyczalnie sprzętu sportowego", Data = [StructuredData.Platform(site)],
                    Description = "Znajdź narty, snowboard, rower lub deskę SUP. Sprawdź dostępność i cenę za wybrany termin, a potem zarezerwuj sprzęt online."
                };
            case ["products"]:
                return new()
                {
                    Path = "/products", Title = "RentSpot — Katalog sprzętu sportowego",
                    Description = "Katalog sprzętu sportowego do wypożyczenia: rowery, narty, snowboard, kajaki, SUP i akcesoria z rezerwacją online."
                };
            case ["map"]:
                return new()
                {
                    Path = "/map", Title = "Mapa wypożyczalni sprzętu sportowego — RentSpot",
                    Description = "Wypożyczalnie sprzętu sportowego na mapie Polski. Sprawdź, gdzie odbierzesz narty, rower lub deskę SUP w wybranym terminie."
                };
            case ["goods"]:
                return new()
                {
                    Path = "/goods", Title = "Woski, smary i akcesoria z wypożyczalni — RentSpot",
                    Description = "Woski i smary do nart, akcesoria i inne rzeczy na sprzedaż prosto z wypożyczalni. Odbiór na miejscu albo wysyłka."
                };
            case [ShopLink.Root]:
                return new()
                {
                    Path = $"/{ShopLink.Root}", Title = "Wypożyczalnie sprzętu sportowego — RentSpot",
                    // Pusta lista nie mówi wyszukiwarce nic, a obniża ocenę całej witryny.
                    Hidden = (await shops.ListAsync(ct)).Count == 0,
                    Description = "Wypożyczalnie nart, rowerów i desek SUP w Polsce: adresy, godziny otwarcia, cennik i wolny sprzęt na wybrany termin."
                };
            case [ShopLink.Root, var slug]:
                return await shops.FindAsync(slug, ct) is { } shop ? Shop(shop, site) : Gone(path);
            case ["products", var id] when Guid.TryParse(id, out var gear):
                return await shops.ReadGearAsync(gear, ct) is { } rented ? Gear(rented.Item, rented.Shop, site) : Gone(path);
            case ["goods", var id] when Guid.TryParse(id, out var good):
                return await shops.ReadGoodAsync(good, ct) is { } sold ? Good(sold.Item, sold.Shop, site) : Gone(path);
            case ["contact"]:
                return new()
                {
                    Path = "/contact", Title = "Kontakt z wypożyczalnią — RentSpot",
                    Description = "Adresy, telefony i godziny otwarcia wypożyczalni w RentSpot. Zadzwoń albo napisz wiadomość do wybranej wypożyczalni."
                };
            case ["reviews"]:
                return new()
                {
                    Path = "/reviews", Title = "Opinie o wypożyczalniach — RentSpot",
                    Description = "Opinie klientów po zakończonym wynajmie: jakość sprzętu, cena i obsługa w wypożyczalniach sprzętu sportowego."
                };
            default:
                return null;
        }
    }

    internal static PageSummary Shop(PublicShop shop, string site) => new()
    {
        Path = $"/{shop.Path}",
        Title = ShopTitle(shop),
        Description = ShopDescription(shop),
        ImageUrl = StructuredData.Absolute(shop.LogoUrl, site) ?? shop.Gear.Select(p => StructuredData.Absolute(p.ImageUrl, site)).FirstOrDefault(image => image is not null),
        // Dopóki właściciel nie włączy widoczności, strona działa z linku, ale nie trafia do wyszukiwarek.
        Hidden = shop.SearchVisible != true,
        ShopId = shop.Id,
        Data = shop.SearchVisible != true ? [] :
        [
            StructuredData.Shop(shop, site),
            StructuredData.Trail(site, ("Wypożyczalnie", ShopLink.Root), (shop.Name, shop.Path))
        ]
    };

    private static PageSummary Gear(ShopItem item, PublicShop shop, string site) => new()
    {
        Path = $"/products/{item.Id:D}",
        Title = $"{item.Name}{InCity(shop)} — RentSpot",
        Description = Sentence(
            $"{item.Name} do wypożyczenia{InCity(shop)}{(item.Price > 0m ? $" od {Money(item.Price)} zł za dzień" : "")}. {shop.Name}.", item.Description),
        ImageUrl = StructuredData.Absolute(item.ImageUrl, site),
        Hidden = shop.SearchVisible == false,
        ShopId = shop.Id,
        Data = shop.SearchVisible != true ? [] :
        [
            StructuredData.Gear(item, shop, site),
            StructuredData.Trail(site, ("Katalog", "products"), (item.Name, $"products/{item.Id:D}"))
        ]
    };

    private static PageSummary Good(ShopItem item, PublicShop shop, string site) => new()
    {
        Path = $"/goods/{item.Id:D}",
        Title = $"{item.Name} — RentSpot",
        Description = Sentence(
            $"{item.Name} za {Money(item.Price)} zł. {shop.Name}{InCity(shop)}, {(shop.ShippingPrice is null ? "odbiór na miejscu" : "odbiór na miejscu lub wysyłka")}.", item.Description),
        ImageUrl = StructuredData.Absolute(item.ImageUrl, site),
        Hidden = shop.SearchVisible == false,
        ShopId = shop.Id,
        Data = shop.SearchVisible != true ? [] :
        [
            StructuredData.Good(item, shop, site),
            StructuredData.Trail(site, ("Do kupienia", "goods"), (item.Name, $"goods/{item.Id:D}"))
        ]
    };

    internal static string ShopTitle(PublicShop shop) =>
        shop.City is { Length: > 0 } city && !shop.Name.Contains(city, StringComparison.CurrentCultureIgnoreCase)
            ? $"{shop.Name}, {city} — cennik i rezerwacja" : $"{shop.Name} — cennik i rezerwacja";

    internal static string ShopDescription(PublicShop shop)
    {
        var categories = shop.Gear.Select(p => p.Category).OfType<string>().Distinct(StringComparer.CurrentCultureIgnoreCase).Take(3).ToList();
        var lowest = shop.Gear.Select(p => p.Price).Where(price => price > 0m).DefaultIfEmpty().Min();
        var facts = new List<string>();
        if (shop.City is { } city)
            facts.Add(city);
        if (categories.Count > 0)
            facts.Add(string.Join(", ", categories.Select(name => name.ToLower(Polish))));
        if (lowest > 0m)
            facts.Add($"od {Money(lowest)} zł za dzień");
        return Sentence(facts.Count == 0 ? "" : $"{char.ToUpper(facts[0][0], Polish)}{string.Join(" · ", facts)[1..]}.", shop.Description ?? "Sprawdź wolny sprzęt na swój termin i zarezerwuj online.");
    }

    private static PageSummary Gone(string path) => new() { Path = path, Hidden = true, Missing = true };

    private static string InCity(PublicShop shop) => shop.City is { Length: > 0 } city ? $", {city}" : string.Empty;

    private static string Money(decimal value) => value.ToString("0.##", Polish);

    /// <summary>Najpierw fakty, potem tyle z opisu sklepu, ile się mieści bez ucinania słowa.</summary>
    private static string Sentence(string facts, string? rest)
    {
        var text = string.Join(' ', $"{facts} {rest}".Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (text.Length <= DescriptionLength)
            return text;
        var cut = text.LastIndexOf(' ', DescriptionLength - 1);
        return $"{text[..(cut > 0 ? cut : DescriptionLength - 1)].TrimEnd(',', '.', ';', ':', '-', '–')}…";
    }
}
