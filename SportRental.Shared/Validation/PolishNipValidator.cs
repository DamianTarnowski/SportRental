using System.ComponentModel.DataAnnotations;

namespace SportRental.Shared.Validation;

/// <summary>
/// Walidacja i normalizacja 10-cyfrowego polskiego numeru NIP (wagi 6-5-7-2-3-4-5-6-7 mod 11)
/// współdzielona między formularzami WASM/SSR oraz warstwą DTO.
/// </summary>
public static class PolishNipValidator
{
    private static readonly int[] Weights = [6, 5, 7, 2, 3, 4, 5, 6, 7];

    public static bool TryNormalize(string? raw, out string? normalized)
    {
        normalized = null;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return true;
        }

        var span = raw.AsSpan().Trim();
        if (span.Length >= 2 &&
            (span[0] is 'P' or 'p') &&
            (span[1] is 'L' or 'l'))
        {
            span = span[2..].TrimStart();
        }

        Span<char> digits = stackalloc char[10];
        var count = 0;

        foreach (var ch in span)
        {
            if (ch is ' ' or '-')
            {
                continue;
            }

            if (!char.IsAsciiDigit(ch))
            {
                return false;
            }

            if (count >= 10)
            {
                return false;
            }

            digits[count++] = ch;
        }

        if (count != 10)
        {
            return false;
        }

        var allSame = true;
        for (var i = 1; i < 10; i++)
        {
            if (digits[i] != digits[0])
            {
                allSame = false;
                break;
            }
        }

        if (allSame)
        {
            return false;
        }

        var sum = 0;
        for (var i = 0; i < 9; i++)
        {
            sum += (digits[i] - '0') * Weights[i];
        }

        var check = sum % 11;
        if (check == 10 || check != digits[9] - '0')
        {
            return false;
        }

        normalized = new string(digits);
        return true;
    }

    public static bool IsValid(string? raw) =>
        !string.IsNullOrWhiteSpace(raw) && TryNormalize(raw, out var normalized) && normalized is { Length: 10 };
}

[AttributeUsage(AttributeTargets.Property | AttributeTargets.Field | AttributeTargets.Parameter)]
public sealed class ValidPolishNipAttribute : ValidationAttribute
{
    public ValidPolishNipAttribute()
        : base("Podaj poprawny 10-cyfrowy numer NIP firmy (np. 526-104-08-28).")
    {
    }

    protected override ValidationResult? IsValid(object? value, ValidationContext validationContext)
    {
        if (value is null || (value is string s && string.IsNullOrWhiteSpace(s)))
        {
            return ValidationResult.Success;
        }

        if (value is string text && PolishNipValidator.TryNormalize(text, out _))
        {
            return ValidationResult.Success;
        }

        var memberNames = validationContext.MemberName is { Length: > 0 } name
            ? new[] { name }
            : null;
        return new ValidationResult(ErrorMessage, memberNames);
    }
}
