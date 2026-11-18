namespace SportRental.Admin.Services;

/// <summary>
/// Resolves the public root of the customer storefront. In the unified .NET 11 Blazor Web App,
/// Admin and Client share the same origin at root (<c>/</c>); an explicitly configured URL
/// remains authoritative if hosted behind a dedicated domain.
/// </summary>
public static class ClientAppUrlResolver
{
    public static string Resolve(IConfiguration configuration, string? adminBaseUrl)
    {
        var configuredClientUrl = configuration["ClientApp:PublicBaseUrl"];
        if (!string.IsNullOrWhiteSpace(configuredClientUrl))
        {
            return configuredClientUrl.TrimEnd('/');
        }

        var normalizedAdminUrl = adminBaseUrl?.TrimEnd('/');
        return string.IsNullOrWhiteSpace(normalizedAdminUrl)
            ? string.Empty
            : normalizedAdminUrl;
    }

    /// <summary>
    /// Resolves an origin that is safe to embed in security-sensitive links.
    /// Production never falls back to Request.Host: the public URL must come
    /// from trusted configuration. HTTP is accepted only for loopback in dev.
    /// </summary>
    public static bool TryResolveSecurityBaseUrl(
        IConfiguration configuration,
        IHostEnvironment environment,
        out string baseUrl)
    {
        var candidate = configuration["ClientApp:PublicBaseUrl"];
        if (string.IsNullOrWhiteSpace(candidate))
        {
            var adminBaseUrl = configuration["Admin:PublicBaseUrl"] ?? configuration["App:BaseUrl"];
            if (!string.IsNullOrWhiteSpace(adminBaseUrl))
                candidate = adminBaseUrl.TrimEnd('/');
        }

        if (string.IsNullOrWhiteSpace(candidate))
        {
            var azureHost = Environment.GetEnvironmentVariable("WEBSITE_HOSTNAME");
            if (!string.IsNullOrWhiteSpace(azureHost))
                candidate = $"https://{azureHost.Trim()}";
        }

        if (string.IsNullOrWhiteSpace(candidate) && environment.IsDevelopment())
            candidate = "http://localhost:5001";

        if (!Uri.TryCreate(candidate, UriKind.Absolute, out var uri) ||
            !string.IsNullOrEmpty(uri.UserInfo) ||
            !string.IsNullOrEmpty(uri.Query) ||
            !string.IsNullOrEmpty(uri.Fragment))
        {
            baseUrl = string.Empty;
            return false;
        }

        var usesHttps = string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
        var usesLocalDevelopmentHttp = environment.IsDevelopment() &&
                                       uri.IsLoopback &&
                                       string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase);
        if (!usesHttps && !usesLocalDevelopmentHttp)
        {
            baseUrl = string.Empty;
            return false;
        }

        baseUrl = uri.GetLeftPart(UriPartial.Path).TrimEnd('/');
        return true;
    }
}
