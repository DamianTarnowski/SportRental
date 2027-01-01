using System.Globalization;
using System.Text;

namespace SportRental.Admin.Services;

/// <summary>Kod sprzętu dla kogoś, kto nie prowadzi własnych kodów: „Narty Atomic” dostaje NAR-001, następne NAR-002.</summary>
internal static class ProductSku
{
    internal static string Next(string name, IEnumerable<string?> taken)
    {
        var words = name.Normalize(NormalizationForm.FormD).ToUpperInvariant().Replace('Ł', 'L')
            .Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(word => string.Concat(word.Where(char.IsAsciiLetterUpper)));
        var prefix = words.FirstOrDefault(word => word.Length >= 3) is { } first ? first[..3] : "SPR";
        var last = taken.Where(code => code?.StartsWith(prefix + "-", StringComparison.OrdinalIgnoreCase) == true)
            .Select(code => int.TryParse(code!.AsSpan(4), NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number < 1_000_000 ? number : 0) // dłuższe to daty i numery seryjne
            .DefaultIfEmpty().Max();
        return $"{prefix}-{(last + 1).ToString("D3", CultureInfo.InvariantCulture)}";
    }
}
