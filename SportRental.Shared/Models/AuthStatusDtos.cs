namespace SportRental.Shared.Models;

/// <summary>
/// Dane zalogowanego użytkownika lub gościa w bezszumowym kontrakcie sesji (<c>GET /api/auth/status</c>
/// oraz transfer z prerenderu SSR przez <c>PersistentComponentState</c>).
/// </summary>
public sealed record AuthStatusUserDto(
    string? Id,
    string? Email,
    Guid? TenantId,
    Guid? CustomerId,
    string[]? Roles);

/// <summary>
/// Odpowiedź <c>200 OK</c> dla <c>GET /api/auth/status</c> — pozwala części klienckiej ustalić stan sesji
/// bez wywoływania sztucznych błędów HTTP <c>401 Unauthorized</c> w konsoli przeglądarki dla gości.
/// </summary>
public sealed record AuthStatusResponse(
    bool Authenticated,
    AuthStatusUserDto? User)
{
    public const string PersistentStateKey = "sr-client-auth-state";
}
