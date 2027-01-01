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
            var whole = digits[..mark];
            var other = digits[mark] == ',' ? '.' : ',';
            if (whole.Contains(other))
            {
                // Inaczej „15,50.” z kropką kończącą zdanie znaczyłoby 1550.
                var groups = whole.TrimStart('+', '-').Split(other);
                if (groups[0].Length is 0 or > 3 || groups.Skip(1).Any(group => group.Length != 3))
                    return null;
                whole = string.Concat(whole.Where(c => c != other));
            }
            digits = $"{whole}.{digits[(mark + 1)..]}";
        }
        return decimal.TryParse(digits, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value)
            ? value : null;
    }

    /// <summary>„1.200” to dla jednych tysiąc dwieście, a dla innych jeden i dwie dziesiąte. Przy cenie nie zgadujemy.</summary>
    public static bool MayMeanThousands(string? text)
    {
        var digits = string.Concat((text ?? string.Empty).Where(c => char.IsAsciiDigit(c) || c is ',' or '.'));
        var mark = digits.IndexOfAny([',', '.']);
        return mark is >= 1 and <= 3 && digits[0] != '0' && digits.Length == mark + 4 && digits.LastIndexOfAny([',', '.']) == mark;
    }
}
