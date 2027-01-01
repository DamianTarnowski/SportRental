using System.ComponentModel.DataAnnotations;

namespace SportRental.Infrastructure.Domain;

/// <summary>
/// Dzienna liczba wejść na publiczne strony z jednego źródła, np. Google albo ChatGPT.
/// Sama liczba: bez adresu IP, przeglądarki i czegokolwiek o osobie.
/// </summary>
public class SearchVisit
{
    /// <summary>Wypożyczalnia, której dotyczyła strona. Pusty identyfikator oznacza strony wspólne, np. katalog.</summary>
    public Guid TenantId { get; set; }

    public DateOnly Day { get; set; }

    [MaxLength(24)]
    public string Source { get; set; } = string.Empty;

    public int Count { get; set; }
}

/// <summary>Ostatni stan publicznej strony zgłoszony wyszukiwarkom. Dzięki niemu zgłaszamy tylko to, co się zmieniło.</summary>
public class SearchPing
{
    [Key, MaxLength(300)]
    public string Path { get; set; } = string.Empty;

    [MaxLength(64)]
    public string Fingerprint { get; set; } = string.Empty;

    public DateTime SentAtUtc { get; set; }
}
