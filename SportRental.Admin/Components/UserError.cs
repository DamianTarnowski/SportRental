using SportRental.Admin.Services.Invoices.Ksef;

namespace SportRental.Admin.Components;

internal static class UserError
{
    /// <summary>
    /// Komunikat dla właściciela. Pokazuje treść tylko naszych, polskich odmów. Błędy bazy i bibliotek
    /// (po angielsku, z nazwami tabel) trafiają do dziennika, a nie na ekran.
    /// </summary>
    internal static string Because(this Exception ex, string what) =>
        ex is KsefApiException || ex is ArgumentException or InvalidOperationException or UnauthorizedAccessException or InvalidDataException &&
        ex.TargetSite?.DeclaringType?.Assembly.GetName().Name?.StartsWith("SportRental", StringComparison.Ordinal) == true
            ? $"{what}: {ex.Message}"
            : $"{what}. Spróbuj ponownie za chwilę.";
}
