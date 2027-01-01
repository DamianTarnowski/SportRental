using Kadr;
using Skan;
using SportRental.Admin.Services.Sales;
using Takt;

namespace SportRental.Admin.Services.Ai;

/// <summary>Zdjęcie albo skan, który model musi zobaczyć.</summary>
internal sealed record GoodsImage(byte[] Data, string ContentType);
internal sealed record GoodsText(string Text);
/// <summary>Nagranie po obróbce: 16 kHz, mono, bez ciszy na początku i końcu.</summary>
internal sealed record GoodsRecording(byte[] Wav);
internal union GoodsMaterial(GoodsImage, GoodsText, GoodsRecording, SaleRefused);

/// <summary>
/// Przygotowuje plik od użytkownika dla modelu. Zdjęcia sprawdza Kadr, dokumenty czyta Skan, a nagrania Takt,
/// więc uszkodzony lub za duży plik kończy się odmową, zanim cokolwiek zapłacimy.
/// </summary>
internal static class GoodsFile
{
    private const int MaxPages = 30;
    private const int MaxScannedPages = 10;
    private const int TooLittleText = 60;

    private static readonly PhotoLimits Photos = new() { MaxBytes = GoodsReader.MaxBytes, MaxSide = 12_000, MaxPixels = 60_000_000 };
    private static readonly ReadLimits Documents = new() { MaxBytes = GoodsReader.MaxBytes, MaxPages = 500 };
    private static readonly RecordingLimits Recordings = new() { MaxBytes = GoodsReader.MaxBytes, MaxDuration = TimeSpan.FromMinutes(5) };

    public static GoodsMaterial Open(byte[] file, string? fileName, CancellationToken ct)
    {
        if (file.Length == 0)
            return new SaleRefused("Ten plik jest pusty.");
        if (PhotoHeader.TryRead(file, out _))
            return OpenPhoto(file, ct);
        // PDF i pliki Office mają własny podpis, więc nie pytamy, czy to muzyka.
        var isDocument = file.AsSpan().StartsWith("%PDF"u8) || file.AsSpan().StartsWith("PK"u8);
        return !isDocument && RecordingInfo.TryRead(file, out _) ? OpenRecording(file, ct) : OpenDocument(file, fileName, ct);
    }

    /// <summary>Mały podgląd do okna edycji, żeby przeglądarka nie pobierała z powrotem całego zdjęcia.</summary>
    public static string? Preview(byte[] photo) =>
        Photo.Process(photo, new() { Width = 320, Height = 320, Output = PhotoOutput.Jpeg, Quality = 82 }, Photos, CancellationToken.None) is PhotoResult.Done small
            ? $"data:image/jpeg;base64,{Convert.ToBase64String(small.Bytes)}" : null;

    private static GoodsMaterial OpenPhoto(byte[] file, CancellationToken ct) =>
        Photo.Process(file, new() { Width = 2000, Height = 2000, Output = PhotoOutput.Jpeg, Quality = 85 }, Photos, ct) switch
        {
            PhotoResult.Done done => new GoodsImage(done.Bytes, "image/jpeg"),
            PhotoResult.Rejected { Reason: PhotoRejection.TooLarge or PhotoRejection.TooManyBytes } => new SaleRefused("To zdjęcie jest za duże. Zrób mniejsze albo prześlij zrzut ekranu."),
            _ => new SaleRefused("Nie da się otworzyć tego zdjęcia. Wybierz inne.")
        };

    private static GoodsMaterial OpenRecording(byte[] file, CancellationToken ct) =>
        Recording.Process(file, new() { TrimSilence = true }, Recordings, ct) switch
        {
            RecordingResult.Done { MayHoldSpeech: true } done => new GoodsRecording(done.Bytes),
            RecordingResult.Done => new SaleRefused("Nie słychać w tym nagraniu słów. Spróbuj jeszcze raz, bliżej mikrofonu."),
            _ => new SaleRefused("Nie da się odtworzyć tego nagrania albo trwa ponad 5 minut.")
        };

    private static GoodsMaterial OpenDocument(byte[] file, string? fileName, CancellationToken ct)
    {
        switch (Document.Read(file, new() { FileName = fileName, LastPage = MaxPages, Words = false }, Documents, ct))
        {
            case ReadResult.Done { Document: var document }:
                var text = document.ToMarkdown();
                int[] scanned = [.. document.Pages.Where(page => page.NeedsOcr).Select(page => page.Number).Take(MaxScannedPages)];
                // Faktura ze skanera nie ma w pliku tekstu, a w cenniku tabela bywa obrazkiem obok tekstu.
                // Takie strony model czyta jak zdjęcie, a krótki dokument dostaje w całości.
                if (scanned.Length > 0 && document.Pages.Count <= MaxScannedPages)
                    return new GoodsImage(file, "application/pdf");
                if (scanned.Length > 0 && text.Length < TooLittleText * scanned.Length
                    && PdfPages.Take(file, scanned, limits: Documents, cancellationToken: ct) is PagesResult.Done pages)
                    return new GoodsImage(pages.Data.ToArray(), "application/pdf");
                return string.IsNullOrWhiteSpace(text) ? new SaleRefused("W tym pliku nie ma tekstu.") : new GoodsText(text);
            case ReadResult.Rejected { Reason: ReadRejection.Password }:
                return new SaleRefused("Ten plik jest zabezpieczony hasłem.");
            case ReadResult.Rejected { Reason: ReadRejection.TooManyBytes or ReadRejection.TooLarge }:
                return new SaleRefused("Ten plik jest za duży. Limit to 20 MB.");
            default:
                return new SaleRefused("Nie umiem otworzyć tego pliku. Użyj zdjęcia, PDF, Excela, Worda, CSV albo XML z KSeF.");
        }
    }
}
