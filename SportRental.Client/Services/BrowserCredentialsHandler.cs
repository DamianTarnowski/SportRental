using Microsoft.AspNetCore.Components.WebAssembly.Http;

namespace SportRental.Client.Services;

// SEC-009: wymusza `credentials: include` w żądaniach fetch WASM, aby ciasteczko HttpOnly
// (__Host-sr_access_token) było automatycznie dołączane do żądań /api/*.
public sealed class BrowserCredentialsHandler : DelegatingHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        request.SetBrowserRequestCredentials(BrowserRequestCredentials.Include);
        return base.SendAsync(request, cancellationToken);
    }
}
