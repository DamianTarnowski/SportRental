namespace SportRental.Client.Services;

public static class ApiBaseUrlResolver
{
    public static string Resolve(string hostAddress, string? configuredBaseUrl)
    {
        var hostUri = new Uri(hostAddress, UriKind.Absolute);
        var hostPath = hostUri.AbsolutePath.TrimEnd('/');

        if (hostPath.EndsWith("/_client", StringComparison.OrdinalIgnoreCase))
        {
            return hostUri.GetLeftPart(UriPartial.Authority);
        }

        // In the unified .NET 11 Blazor Web App, the client and API share the same origin by default.
        // An explicit non-empty Api:BaseUrl remains authoritative for standalone WASM dev hosting.
        return string.IsNullOrWhiteSpace(configuredBaseUrl)
            ? hostUri.GetLeftPart(UriPartial.Authority)
            : configuredBaseUrl.TrimEnd('/');
    }
}
