using System.Diagnostics;
using Druk;

namespace SportRental.Admin.Services.Documents;

/// <summary>Zapisuje dokument jako PDF/A-2b: kroje i opis barw są w pliku, więc po latach wygląda tak samo.</summary>
internal static class PdfPrinter
{
    /// <summary>Drukowany zamiast znaku, którego nie ma żaden krój, np. emoji. Dokument powstaje, a w logu zostaje ostrzeżenie.</summary>
    public const char MissingCharacter = '□';

    private static readonly PdfOptions Options = new() { Standard = PdfStandard.PdfA2b, Replacement = new(MissingCharacter) };

    /// <param name="document">Co wydrukować.</param>
    /// <param name="name">Nazwa dokumentu w dopełniaczu, do logu i komunikatu, np. „faktury FV/2026/0001”.</param>
    /// <param name="logger">Log; dostaje też powód odmowy.</param>
    /// <param name="ct">Przerywa pracę.</param>
    /// <exception cref="InvalidOperationException">Dokumentu nie da się złożyć. Komunikat nadaje się do pokazania użytkownikowi.</exception>
    public static byte[] Print(Document document, string name, ILogger logger, CancellationToken ct = default)
    {
        switch (document.ToPdf(Options, ct))
        {
            case PdfResult.Done done:
                if (done.Replaced.Count > 0)
                    logger.LogWarning(
                        "PDF {Document}: żaden krój nie ma znaków {Characters}, wydrukowano {Replacement}",
                        name,
                        string.Join(", ", done.Replaced.Select(rune => $"U+{rune.Value:X4}")),
                        MissingCharacter);
                return done.Bytes;
            case PdfResult.Rejected rejected:
                logger.LogError("PDF {Document} nie powstał ({Reason}, {Where}): {Message}", name, rejected.Reason, rejected.Where, rejected.Message);
                throw new InvalidOperationException($"Nie udało się przygotować PDF {name}.");
            default:
                throw new UnreachableException();
        }
    }
}
