using MudBlazor.Utilities;

namespace SportRental.Admin.Services.UI;

/// <summary>
/// Predefiniowana paleta barw marki RentSpot oraz bezpieczna normalizacja wyjścia próbnika <c>MudColorPicker</c>
/// do zamkniętego formatu <c>#RRGGBB</c> wymaganego przez <see cref="SportRental.Shared.Branding.BrandColor"/>.
/// </summary>
public static class BrandColorPalette
{
    public static IReadOnlyList<MudColor> Swatches { get; } =
    [
        new("#1B2350"), // Deep Navy 900
        new("#2F3C7E"), // Navy 700
        new("#C83645"), // RentSpot Coral 500 (WCAG AA 5.14:1 na bieli)
        new("#9E2730"), // Coral 700
        new("#157347"), // Forest Emerald (WCAG AA 5.87:1)
        new("#0F766E"), // Deep Teal
        new("#1D4ED8"), // Alpine Blue
        new("#6D28D9"), // Summit Violet
        new("#A35F00"), // Warm Amber (WCAG AA 4.61:1)
        new("#334155"), // Slate 700
    ];

    /// <summary>
    /// Konwertuje tekst zwrócony przez <c>MudColorPicker</c> (np. <c>#2f3c7e</c> lub 8-znakowe <c>#2f3c7eff</c> przy pełnym kryciu)
    /// do 6-znakowego <c>#RRGGBB</c>, zachowując inne wpisy użytkownika do walidacji w <c>BrandColor.NormalizeHex</c>.
    /// </summary>
    public static string? NormalizePickerText(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var trimmed = raw.Trim();
        if (trimmed.Length == 9
            && trimmed[0] == '#'
            && trimmed.AsSpan(7, 2).Equals("FF", StringComparison.OrdinalIgnoreCase)
            && IsHexSpan(trimmed.AsSpan(1, 6)))
        {
            return string.Concat("#", trimmed.AsSpan(1, 6)).ToUpperInvariant();
        }

        if (trimmed.Length == 7 && trimmed[0] == '#' && IsHexSpan(trimmed.AsSpan(1, 6)))
        {
            return trimmed.ToUpperInvariant();
        }

        return trimmed;
    }

    private static bool IsHexSpan(ReadOnlySpan<char> chars)
    {
        foreach (var ch in chars)
        {
            var ok = ch is >= '0' and <= '9' or >= 'A' and <= 'F' or >= 'a' and <= 'f';
            if (!ok)
            {
                return false;
            }
        }

        return true;
    }
}
