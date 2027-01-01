using System.Globalization;
using System.Text;

namespace SportRental.Shared.Services;

/// <summary>
/// Adres publicznej strony wypożyczalni, np. <c>wypozyczalnie/fala-sport-wicie-b7d412fa</c>.
/// Sklep rozpoznajemy po ośmiu ostatnich znakach, więc stary link działa także po zmianie nazwy.
/// </summary>
public static class ShopLink
{
    public const string Root = "wypozyczalnie";
    private const int KeyLength = 8;
    private const int MaxWords = 60;

    public static string Path(Guid shopId, string? name, string? city)
    {
        var words = Words(name);
        var place = Words(city);
        if (place.Length > 0 && !$"-{words}-".Contains($"-{place}-", StringComparison.Ordinal))
            words = words.Length == 0 ? place : $"{Shorten(words, MaxWords - place.Length)}-{place}";
        words = Shorten(words, MaxWords);
        var key = shopId.ToString("N")[..KeyLength];
        return words.Length == 0 ? $"{Root}/{key}" : $"{Root}/{words}-{key}";
    }

    /// <summary>Początek identyfikatora wypożyczalni albo null, gdy adres nie pochodzi od nas.</summary>
    public static string? Key(string? slug)
    {
        if (slug is null || slug.Length < KeyLength)
            return null;
        var key = slug[^KeyLength..].ToLowerInvariant();
        return key.All(char.IsAsciiHexDigitLower) && (slug.Length == KeyLength || slug[^(KeyLength + 1)] == '-') ? key : null;
    }

    private static string Shorten(string words, int length)
    {
        if (words.Length <= length)
            return words;
        var cut = words.LastIndexOf('-', Math.Max(0, length));
        return (cut > 0 ? words[..cut] : words[..Math.Max(0, length)]).Trim('-');
    }

    private static string Words(string? value)
    {
        var text = new StringBuilder();
        foreach (var letter in (value ?? string.Empty).Replace('ł', 'l').Replace('Ł', 'L').Normalize(NormalizationForm.FormD))
        {
            if (char.IsAsciiLetterOrDigit(letter))
                text.Append(char.ToLowerInvariant(letter));
            else if (CharUnicodeInfo.GetUnicodeCategory(letter) != UnicodeCategory.NonSpacingMark && text.Length > 0 && text[^1] != '-')
                text.Append('-');
        }
        return text.ToString().Trim('-');
    }
}
