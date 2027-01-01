using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query.SqlExpressions;

namespace SportRental.Infrastructure.Data;

/// <summary>Szukanie bez rozróżniania wielkości liter i polskich znaków: „rekawice” znajdują „Rękawice”.</summary>
public static class PolishSearch
{
    private const string Letters = "ąćęłńóśźżĄĆĘŁŃÓŚŹŻ";
    private const string Ascii = "acelnoszzacelnoszz";

    /// <summary>W zapytaniu do PostgreSQL to <c>translate(lower(kolumna), …)</c>.</summary>
    public static string Plain(string text) => string.Create(text.Length, text, static (span, source) =>
    {
        for (var i = 0; i < span.Length; i++)
            span[i] = Letters.IndexOf(source[i], StringComparison.Ordinal) is >= 0 and var at ? Ascii[at] : char.ToLowerInvariant(source[i]);
    });

    /// <summary>Wzorzec „zawiera” do <c>EF.Functions.Like(PolishSearch.Plain(kolumna), wzorzec, "\\")</c>.</summary>
    public static string Pattern(string text) => $"%{Plain(text.Trim())
        .Replace("\\", "\\\\", StringComparison.Ordinal).Replace("%", "\\%", StringComparison.Ordinal).Replace("_", "\\_", StringComparison.Ordinal)}%";

    internal static void Map(ModelBuilder model) =>
        model.HasDbFunction(typeof(PolishSearch).GetMethod(nameof(Plain), [typeof(string)])!).HasTranslation(static args =>
        {
            var text = args[0];
            return Function("translate", Function("lower", text), new SqlConstantExpression(Letters, text.TypeMapping), new SqlConstantExpression(Ascii, text.TypeMapping));

            static SqlFunctionExpression Function(string name, params SqlExpression[] values) =>
                new(name, values, nullable: true, [.. values.Select((_, i) => i == 0)], typeof(string), values[0].TypeMapping);
        });
}
