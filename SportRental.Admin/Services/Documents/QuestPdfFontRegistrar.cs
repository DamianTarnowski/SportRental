using QuestPDF.Drawing;

namespace SportRental.Admin.Services.Documents;

/// <summary>
/// Współdzielona, bezpieczna wielowątkowo rejestracja osadzonych czcionek <c>Outfit</c>
/// (Regular, SemiBold, Bold) z pełnym pokryciem polskich znaków diakrytycznych dla dokumentów QuestPDF
/// (zarówno umów wypożyczenia, jak i faktur VAT na kontenerach Linux).
/// </summary>
public static class QuestPdfFontRegistrar
{
    public const string FontFamilyName = "Outfit";

    private static readonly string[] FontResources =
    [
        "SportRental.Assets.Outfit-Regular.ttf",
        "SportRental.Assets.Outfit-SemiBold.ttf",
        "SportRental.Assets.Outfit-Bold.ttf"
    ];

    private static readonly Lock SyncRoot = new();
    private static bool _registered;

    public static void EnsureRegistered()
    {
        if (_registered)
        {
            return;
        }

        lock (SyncRoot)
        {
            if (_registered)
            {
                return;
            }

            var assembly = typeof(QuestPdfFontRegistrar).Assembly;
            foreach (var resourceName in FontResources)
            {
                using var stream = assembly.GetManifestResourceStream(resourceName)
                    ?? throw new InvalidOperationException($"Brak osadzonej czcionki PDF: {resourceName}");
                FontManager.RegisterFont(stream);
            }

            _registered = true;
        }
    }
}
