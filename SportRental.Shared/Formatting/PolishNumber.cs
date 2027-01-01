using System.Globalization;

namespace SportRental.Shared.Formatting;

/// <summary>Liczba wpisana ręcznie: „15,50”, „15.50”, „1 200,50 zł” znaczą to, co widać.</summary>
public static class PolishNumber
{
    public static decimal? Read(string? text)
    {
        var digits = string.Concat((text ?? string.Empty).Replace("zł", "", StringComparison.OrdinalIgnoreCase).Where(c => !char.IsWhiteSpace(c)));
        // Ostatni znak to przecinek dziesiętny. Drugi rodzaj znaku przed nim dzieli tysiące: „1.200,50”.
        var mark = digits.LastIndexOfAny([',', '.']);
        if (mark >= 0)
        {
            var whole = digits[..mark].Replace(digits[mark] == ',' ? "." : ",", "", StringComparison.Ordinal);
            digits = $"{whole}.{digits[(mark + 1)..]}";
        }
        return decimal.TryParse(digits, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value)
            ? value : null;
    }
}
