namespace SportRental.Shared.Services;

public interface IClientAuthStateNotifier
{
    Task MarkUserAsAuthenticatedAsync(string? userId = null, string? email = null);
    Task<bool> MarkUserAsLoggedOutAsync();
}
