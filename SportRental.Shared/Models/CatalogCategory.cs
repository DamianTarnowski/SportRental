namespace SportRental.Shared.Models;

/// <summary>Older shops used plurals. Map only known equivalents, never arbitrary substrings.</summary>
public static class CatalogCategory
{
    public static string? FilterName(string? category) => category?.Trim().ToLowerInvariant() switch
    {
        "rower" or "rowery" => "Rower",
        "snowboard" or "snowboardy" => "Snowboard",
        "kajak" or "kajaki" => "Kajak",
        "kask" or "kaski" => "Kask",
        _ => category?.Trim()
    };

    public static string? PluralAlias(string canonical) => canonical switch
    {
        "rower" => "rowery",
        "snowboard" => "snowboardy",
        "kajak" => "kajaki",
        "kask" => "kaski",
        _ => null
    };

    public static string? Illustration(string? category, bool thumbnail = false) =>
        Illustration(category, null, thumbnail);

    // Names may narrow a recognized category. Only fixed keys become file names.
    public static string? Illustration(string? category, string? name, bool thumbnail = false)
    {
        var key = FilterName(category)?.ToLowerInvariant() switch
        {
            "rower" when IsCityBike(name) => "city-bike",
            "rower" => "bikes",
            "narty" => "skis",
            "snowboard" => "snowboard",
            "sup" or "deski sup" or "deska sup" => "sup",
            "kajak" => "kayak",
            "buty" or "buty narciarskie" => "boots",
            "kask" => "helmets",
            "akcesoria" or "plecaki" or "trekking" => "gear",
            _ => null
        };
        return key is null ? null : $"/images/outdoors/{key}{(thumbnail ? "-384" : "")}.webp";
    }

    private static bool IsCityBike(string? name)
    {
        const string prefix = "Rower miejski";
        var text = name.AsSpan().Trim();
        return text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
               (text.Length == prefix.Length || char.IsWhiteSpace(text[prefix.Length]));
    }
}
