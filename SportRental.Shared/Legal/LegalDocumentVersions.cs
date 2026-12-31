namespace SportRental.Shared.Legal;

/// <summary>
/// Publiczne wersje dokumentów prawnych obowiązujących w aplikacji klienckiej.
/// Zmiana treści wymagająca ponownej akceptacji musi otrzymać nową wersję.
/// </summary>
public static class LegalDocumentVersions
{
    public const string Terms = "2027-01-01";
    public const string Privacy = "2027-01-01";

    public static DateTime EffectiveFromUtc { get; } =
        new(2027, 1, 1, 0, 0, 0, DateTimeKind.Utc);
}
