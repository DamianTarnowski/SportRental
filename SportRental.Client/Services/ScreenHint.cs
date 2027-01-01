using Microsoft.AspNetCore.Components;

namespace SportRental.Client.Services;

/// <summary>
/// Czy klient ogląda stronę na telefonie. Serwer poznaje to po nagłówkach, więc pierwszy obraz ma od razu właściwy układ.
/// Po uruchomieniu strony szerokość sprawdza przeglądarka, a wynik zostaje na czas przechodzenia między stronami.
/// </summary>
public sealed class ScreenHint
{
    [PersistentState] public bool Phone { get; set; }

    /// <param name="mobile">Nagłówek Sec-CH-UA-Mobile. Wysyłają go tylko przeglądarki z rodziny Chromium.</param>
    /// <param name="userAgent">Nagłówek User-Agent. Telefony, także robot Google, mają w nim „Mobi”.</param>
    public static bool IsPhone(string? mobile, string? userAgent) => mobile switch
    {
        "?1" => true,
        "?0" => false,
        _ => userAgent is not null && userAgent.Contains("Mobi", StringComparison.Ordinal) && !userAgent.Contains("iPad", StringComparison.Ordinal)
    };
}
