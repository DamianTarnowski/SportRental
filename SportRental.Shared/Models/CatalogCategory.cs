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
}
