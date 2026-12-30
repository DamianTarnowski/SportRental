using Druk;
using Druk.Fonts;

namespace SportRental.Admin.Services.Documents;

/// <summary>
/// Kroje dokumentów PDF: Outfit z zasobów aplikacji, a dla znaków, których Outfit nie ma (np. cyrylica w nazwisku klienta), Liberation Sans.
/// Kroje systemu nie są używane, więc wydruk jest taki sam na każdym serwerze. Wczytane raz, wspólne dla wszystkich dokumentów i wątków.
/// </summary>
internal static class PdfFonts
{
    private static readonly Lazy<FontFamily> LazyOutfit = new(() => new FontFamily(Load("Regular")) { Bold = Load("Bold") });

    private static readonly Lazy<TextStyle> LazySemiBold = new(() =>
    {
        var font = Load("SemiBold");
        return new TextStyle { Font = new FontFamily(font) { Bold = font } };
    });

    public static FontFamily Outfit => LazyOutfit.Value;

    /// <summary>Pogrubienie pośrednie, słabsze niż <see cref="TextStyle.Strong"/>.</summary>
    public static TextStyle SemiBold => LazySemiBold.Value;

    public static IReadOnlyList<FontFamily> Fallback { get; } = [Liberation.Sans];

    private static Font Load(string weight)
    {
        var name = $"SportRental.Assets.Outfit-{weight}.ttf";
        using var stream = typeof(PdfFonts).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"Brak osadzonej czcionki PDF: {name}");
        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        return Font.Load(bytes);
    }
}
