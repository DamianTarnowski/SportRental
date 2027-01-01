using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Unicode;

namespace SportRental.Admin.Services.Visibility;

/// <summary>
/// Opis strony w schema.org (JSON-LD). Mówi wyszukiwarkom i asystentom AI to samo, co widać na stronie:
/// kto wypożycza, gdzie, kiedy jest otwarte i ile kosztuje.
/// </summary>
internal static class StructuredData
{
    private const string Currency = "PLN";
    // Wynajem ma w schema.org osobny rodzaj oferty. Bez niego dzienna stawka wyglądałaby jak cena sprzedaży.
    private const string LeaseOut = "http://purl.org/goodrelations/v1#LeaseOut";
    private static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.Create(UnicodeRanges.All) };

    /// <summary>Domyślne kodowanie zamienia też znaki &lt; i &gt;, więc opis wpisany przez sklep nie zamknie znacznika script.</summary>
    internal static string Script(JsonNode node) =>
        $"<script type=\"application/ld+json\">{node.ToJsonString(Json)}</script>";

    internal static JsonObject Platform(string site) => new()
    {
        ["@context"] = "https://schema.org",
        ["@graph"] = new JsonArray(
            new JsonObject
            {
                ["@type"] = "Organization", ["@id"] = $"{site}/#organization", ["name"] = "RentSpot", ["url"] = $"{site}/",
                ["logo"] = $"{site}/favicon.png",
                ["description"] = "Platforma rezerwacji sprzętu sportowego z polskich wypożyczalni i system do prowadzenia wypożyczalni."
            },
            new JsonObject
            {
                ["@type"] = "WebSite", ["@id"] = $"{site}/#website", ["name"] = "RentSpot", ["url"] = $"{site}/",
                ["inLanguage"] = "pl-PL", ["publisher"] = new JsonObject { ["@id"] = $"{site}/#organization" }
            })
    };

    internal static JsonObject Shop(PublicShop shop, string site)
    {
        var url = $"{site}/{shop.Path}";
        var node = Seller(shop, site);
        node["@context"] = "https://schema.org";
        node["url"] = url;
        Put(node, "description", shop.Description);
        Put(node, "email", shop.Email);
        Put(node, "logo", Absolute(shop.LogoUrl, site));
        Put(node, "image", Absolute(shop.LogoUrl, site) ?? shop.Gear.Select(p => Absolute(p.ImageUrl, site)).FirstOrDefault(image => image is not null));
        if (shop is { Lat: { } lat, Lon: { } lon })
            node["geo"] = new JsonObject { ["@type"] = "GeoCoordinates", ["latitude"] = Math.Round(lat, 6), ["longitude"] = Math.Round(lon, 6) };
        if (shop.Week is { Count: > 0 } week)
            node["openingHoursSpecification"] = new JsonArray([.. week
                .GroupBy(day => (day.Open, day.Close))
                .Select(hours => (JsonNode)Hours(hours.Key.Open, hours.Key.Close, new JsonArray([.. hours.Select(day => (JsonNode)$"https://schema.org/{day.Day}")])))]);
        if (shop.SpecialDays.Count > 0)
            node["specialOpeningHoursSpecification"] = new JsonArray([.. shop.SpecialDays.Select(day =>
            {
                // Dzień wolny ma w schema.org godziny od 00:00 do 00:00.
                var hours = Hours(day.Open ?? TimeOnly.MinValue, day.Close ?? TimeOnly.MinValue, null);
                hours["validFrom"] = day.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                hours["validThrough"] = day.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                return (JsonNode)hours;
            })]);
        var prices = shop.Gear.Select(p => p.Price).Where(price => price > 0m).ToList();
        if (prices.Count > 0)
            node["priceRange"] = prices.Min() == prices.Max() ? $"{Money(prices.Min())} zł za dzień" : $"{Money(prices.Min())}–{Money(prices.Max())} zł za dzień";
        if (shop.ReviewCount > 0)
            node["aggregateRating"] = new JsonObject
            {
                ["@type"] = "AggregateRating", ["ratingValue"] = shop.ReviewAverage, ["bestRating"] = 10, ["worstRating"] = 1, ["reviewCount"] = shop.ReviewCount
            };
        var offers = shop.Gear.Where(p => p.Price > 0m).Take(30).Select(p => (JsonNode)Rental(p, shop, site, nested: true))
            .Concat(shop.Goods.Take(30).Select(p => (JsonNode)Sale(p, shop, site, nested: true))).ToArray();
        if (offers.Length > 0)
            node["makesOffer"] = new JsonArray(offers);
        return node;
    }

    internal static JsonObject Gear(ShopItem item, PublicShop shop, string site)
    {
        var node = Product(item, $"{site}/products/{item.Id:D}", site);
        if (item.Price > 0m)
            node["offers"] = Rental(item, shop, site);
        return node;
    }

    internal static JsonObject Good(ShopItem item, PublicShop shop, string site)
    {
        var node = Product(item, $"{site}/goods/{item.Id:D}", site);
        node["offers"] = Sale(item, shop, site);
        return node;
    }

    internal static JsonObject Trail(string site, params (string Name, string Path)[] steps) => new()
    {
        ["@context"] = "https://schema.org",
        ["@type"] = "BreadcrumbList",
        ["itemListElement"] = new JsonArray([.. steps.Select((step, index) => (JsonNode)new JsonObject
        {
            ["@type"] = "ListItem", ["position"] = index + 1, ["name"] = step.Name, ["item"] = $"{site}/{step.Path}"
        })])
    };

    private static JsonObject Product(ShopItem item, string url, string site)
    {
        var node = new JsonObject { ["@context"] = "https://schema.org", ["@type"] = "Product", ["@id"] = $"{url}#product", ["name"] = item.Name, ["url"] = url };
        Put(node, "description", item.Description);
        Put(node, "image", Absolute(item.ImageUrl, site));
        Put(node, "category", item.Category);
        if (item.Producer is { Length: > 0 } brand)
            node["brand"] = new JsonObject { ["@type"] = "Brand", ["name"] = brand };
        return node;
    }

    private static JsonObject Rental(ShopItem item, PublicShop shop, string site, bool nested = false)
    {
        var prices = new JsonArray(PerUnit(item.Price, "DAY"));
        if (item.HourlyPrice is { } hourly)
            prices.Add(PerUnit(hourly, "HUR"));
        var offer = new JsonObject
        {
            ["@type"] = "Offer",
            ["businessFunction"] = LeaseOut,
            ["url"] = $"{site}/products/{item.Id:D}",
            ["priceSpecification"] = prices,
            ["availability"] = item.Quantity > 0 ? "https://schema.org/InStock" : "https://schema.org/OutOfStock"
        };
        if (nested)
            offer["itemOffered"] = Short(item, site);
        else
            offer["seller"] = Seller(shop, site);
        return offer;
    }

    private static JsonObject Sale(ShopItem item, PublicShop shop, string site, bool nested = false)
    {
        var offer = new JsonObject
        {
            ["@type"] = "Offer",
            ["url"] = $"{site}/goods/{item.Id:D}",
            ["price"] = Money(item.Price),
            ["priceCurrency"] = Currency,
            ["availability"] = item.Quantity > 0 ? "https://schema.org/InStock" : "https://schema.org/OutOfStock",
            ["itemCondition"] = "https://schema.org/NewCondition"
        };
        if (nested)
        {
            offer["itemOffered"] = Short(item, site);
            return offer;
        }

        if (shop.ShippingPrice is { } shipping)
            offer["shippingDetails"] = new JsonObject
            {
                ["@type"] = "OfferShippingDetails",
                ["shippingRate"] = new JsonObject { ["@type"] = "MonetaryAmount", ["value"] = Money(shipping), ["currency"] = Currency },
                ["shippingDestination"] = new JsonObject { ["@type"] = "DefinedRegion", ["addressCountry"] = "PL" }
            };
        // Te same zasady, co w regulaminie platformy: 14 dni, koszt odesłania po stronie kupującego.
        offer["hasMerchantReturnPolicy"] = new JsonObject
        {
            ["@type"] = "MerchantReturnPolicy", ["applicableCountry"] = "PL",
            ["returnPolicyCategory"] = "https://schema.org/MerchantReturnFiniteReturnWindow", ["merchantReturnDays"] = 14,
            ["returnMethod"] = "https://schema.org/ReturnByMail", ["returnFees"] = "https://schema.org/ReturnFeesCustomerResponsibility"
        };
        offer["seller"] = Seller(shop, site);
        return offer;
    }

    private static JsonObject Seller(PublicShop shop, string site)
    {
        var node = new JsonObject { ["@type"] = "SportingGoodsStore", ["@id"] = $"{site}/{shop.Path}#shop", ["name"] = shop.Name, ["url"] = $"{site}/{shop.Path}" };
        Put(node, "telephone", shop.Phone);
        if (shop.Address is not null || shop.City is not null)
        {
            var address = new JsonObject { ["@type"] = "PostalAddress", ["addressCountry"] = "PL" };
            Put(address, "streetAddress", shop.Street);
            Put(address, "postalCode", shop.PostalCode);
            Put(address, "addressLocality", shop.City);
            Put(address, "addressRegion", shop.Region);
            node["address"] = address;
        }
        return node;
    }

    private static JsonObject Short(ShopItem item, string site)
    {
        var node = new JsonObject { ["@type"] = "Product", ["name"] = item.Name };
        Put(node, "category", item.Category);
        Put(node, "image", Absolute(item.ImageUrl, site));
        return node;
    }

    private static JsonObject PerUnit(decimal price, string unit) => new()
    {
        ["@type"] = "UnitPriceSpecification", ["price"] = Money(price), ["priceCurrency"] = Currency, ["unitCode"] = unit,
        ["referenceQuantity"] = new JsonObject { ["@type"] = "QuantitativeValue", ["value"] = 1, ["unitCode"] = unit }
    };

    private static JsonObject Hours(TimeOnly open, TimeOnly close, JsonArray? days)
    {
        var node = new JsonObject { ["@type"] = "OpeningHoursSpecification" };
        if (days is not null)
            node["dayOfWeek"] = days;
        node["opens"] = open.ToString("HH:mm", CultureInfo.InvariantCulture);
        node["closes"] = close.ToString("HH:mm", CultureInfo.InvariantCulture);
        return node;
    }

    private static string Money(decimal value) => value.ToString("0.##", CultureInfo.InvariantCulture);

    private static void Put(JsonObject node, string name, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
            node[name] = value;
    }

    /// <summary>Pełny adres pliku. Starsze zdjęcia zapisane w treści (data:) pomijamy, bo wyszukiwarka ich nie pobierze.</summary>
    internal static string? Absolute(string? url, string site) =>
        string.IsNullOrWhiteSpace(url) || url.StartsWith("data:", StringComparison.OrdinalIgnoreCase) ? null
        : url.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ? url
        : $"{site}/{url.TrimStart('/')}";
}
