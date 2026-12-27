namespace SportRental.Admin.Services;

/// <summary>
/// Resolves the public root of the customer storefront and canonical application links.
/// In the unified .NET 11 Blazor Web App, Admin and Client share the same origin at root (<c>/</c>);
/// an explicitly configured URL (<c>App:PublicBaseUrl</c>, <c>ClientApp:PublicBaseUrl</c>,
/// <c>Admin:PublicBaseUrl</c>, or <c>App:BaseUrl</c>) remains authoritative, while
/// <c>App:AllowedPublicHosts</c> enables safe multi-domain transitions (e.g. <c>*.azurewebsites.net</c>
/// + apex domain + <c>www</c>) without trusting arbitrary <c>Host</c> headers.
/// </summary>
public static class ClientAppUrlResolver
{
    public static string Resolve(IConfiguration configuration, string? adminBaseUrl)
    {
        var configuredClientUrl = configuration["ClientApp:PublicBaseUrl"]
            ?? configuration["App:PublicBaseUrl"];
        if (!string.IsNullOrWhiteSpace(configuredClientUrl))
        {
            return configuredClientUrl.Trim().TrimEnd('/');
        }

        var normalizedAdminUrl = adminBaseUrl?.Trim().TrimEnd('/');
        return string.IsNullOrWhiteSpace(normalizedAdminUrl)
            ? string.Empty
            : normalizedAdminUrl;
    }

    /// <summary>
    /// Resolves the canonical application base URL for background workers, SMS confirmation links,
    /// and transactional emails across all supported configuration keys.
    /// </summary>
    public static string ResolveApplicationBaseUrl(
        IConfiguration configuration,
        string defaultFallback = "http://localhost:5001")
    {
        foreach (var rawCandidate in new[]
                 {
                     configuration["App:PublicBaseUrl"],
                     configuration["ClientApp:PublicBaseUrl"],
                     configuration["Admin:PublicBaseUrl"],
                     configuration["App:BaseUrl"]
                 })
        {
            if (!string.IsNullOrWhiteSpace(rawCandidate) &&
                Uri.TryCreate(rawCandidate.Trim(), UriKind.Absolute, out var parsed) &&
                (string.Equals(parsed.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(parsed.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)) &&
                string.IsNullOrEmpty(parsed.UserInfo) &&
                string.IsNullOrEmpty(parsed.Query) &&
                string.IsNullOrEmpty(parsed.Fragment))
            {
                return parsed.GetLeftPart(UriPartial.Path).TrimEnd('/');
            }
        }

        var canonicalHost = NormalizeTrustedHostname(configuration["App:CanonicalHost"]);
        if (!string.IsNullOrEmpty(canonicalHost))
        {
            return $"https://{canonicalHost}";
        }

        var azureHost = NormalizeTrustedHostname(Environment.GetEnvironmentVariable("WEBSITE_HOSTNAME"));
        if (!string.IsNullOrEmpty(azureHost))
        {
            return $"https://{azureHost}";
        }

        return defaultFallback;
    }

    /// <summary>
    /// Resolves an origin that is safe to embed in security-sensitive links.
    /// Production never trusts unverified <c>Request.Host</c> headers: the public URL must come
    /// from trusted configuration. HTTP is accepted only for loopback in dev.
    /// </summary>
    public static bool TryResolveSecurityBaseUrl(
        IConfiguration configuration,
        IHostEnvironment environment,
        out string baseUrl) =>
        TryResolveSecurityBaseUrl(configuration, environment, httpContext: null, out baseUrl);

    /// <summary>
    /// Resolves a security-safe origin, preserving the active request host when (and only when)
    /// that hostname matches an explicitly configured trusted host (<c>App:AllowedPublicHosts</c>,
    /// <c>ClientApp:AllowedHosts</c>, configured base URLs, or <c>WEBSITE_HOSTNAME</c>).
    /// </summary>
    public static bool TryResolveSecurityBaseUrl(
        IConfiguration configuration,
        IHostEnvironment environment,
        HttpContext? httpContext,
        out string baseUrl)
    {
        var primaryCandidate = ResolvePrimaryCandidate(configuration, environment);

        if (httpContext?.Request.Host.HasValue == true)
        {
            var requestHost = httpContext.Request.Host.Host;
            if (!string.IsNullOrWhiteSpace(requestHost))
            {
                var primaryHost = TryExtractHost(primaryCandidate);
                if (string.IsNullOrEmpty(primaryHost) ||
                    !string.Equals(requestHost, primaryHost, StringComparison.OrdinalIgnoreCase))
                {
                    var matchedAllowedHost = MatchTrustedPublicHost(configuration, requestHost);
                    if (!string.IsNullOrEmpty(matchedAllowedHost))
                    {
                        baseUrl = $"https://{matchedAllowedHost}";
                        return true;
                    }
                }
            }
        }

        return TryValidateCandidateUri(primaryCandidate, environment, out baseUrl);
    }

    /// <summary>
    /// Resolves a Host-header-safe origin for account security emails (password reset, email
    /// confirmation, change-email links). Production strictly uses trusted configuration and never
    /// reflects an arbitrary <c>Host</c> header; Development/Testing may also use a loopback
    /// request origin (e.g., ephemeral ports in E2E) while still rejecting non-loopback hosts.
    /// </summary>
    public static string ResolveAccountSecurityLinkBaseUrl(
        IConfiguration configuration,
        IHostEnvironment environment,
        HttpContext? httpContext)
    {
        if (TryResolveSecurityBaseUrl(configuration, environment, httpContext, out var resolved))
        {
            return resolved;
        }

        if (environment.IsDevelopment() || environment.IsEnvironment("Testing"))
        {
            if (httpContext?.Request.Host.HasValue == true &&
                IsLoopbackRequestHost(httpContext.Request.Host.Host))
            {
                var scheme = string.Equals(httpContext.Request.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
                    ? Uri.UriSchemeHttps
                    : Uri.UriSchemeHttp;
                return $"{scheme}://{httpContext.Request.Host.Value}".TrimEnd('/');
            }

            return ResolveApplicationBaseUrl(configuration);
        }

        // Fail-closed w Production/Staging: nigdy nie generuj linków resetu/potwierdzenia konta
        // z niezweryfikowanego HTTP ani domyślnego fallbacku http://localhost:5001.
        throw new InvalidOperationException(
            "Brak skonfigurowanego zaufanego adresu HTTPS (App:PublicBaseUrl / App:CanonicalHost) do generowania linków bezpieczeństwa konta.");
    }

    private static bool IsLoopbackRequestHost(string? host)
    {
        if (string.IsNullOrWhiteSpace(host))
            return false;

        if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase))
            return true;

        return System.Net.IPAddress.TryParse(host, out var ip) && System.Net.IPAddress.IsLoopback(ip);
    }

    /// <summary>
    /// Validates and normalizes <c>App:CanonicalHost</c> (bare hostname without scheme or path).
    /// Returns <see langword="null"/> when not configured or invalid.
    /// </summary>
    public static string? ResolveCanonicalHost(IConfiguration configuration) =>
        NormalizeTrustedHostname(configuration["App:CanonicalHost"]);

    private static string? ResolvePrimaryCandidate(IConfiguration configuration, IHostEnvironment environment)
    {
        var candidate = FirstNonEmpty(
            configuration["App:PublicBaseUrl"],
            configuration["ClientApp:PublicBaseUrl"],
            configuration["Admin:PublicBaseUrl"],
            configuration["App:BaseUrl"]);

        if (string.IsNullOrWhiteSpace(candidate))
        {
            var canonicalHost = NormalizeTrustedHostname(configuration["App:CanonicalHost"]);
            if (!string.IsNullOrEmpty(canonicalHost))
                candidate = $"https://{canonicalHost}";
        }

        if (string.IsNullOrWhiteSpace(candidate))
        {
            var azureHost = NormalizeTrustedHostname(Environment.GetEnvironmentVariable("WEBSITE_HOSTNAME"));
            if (!string.IsNullOrEmpty(azureHost))
                candidate = $"https://{azureHost}";
        }

        if (string.IsNullOrWhiteSpace(candidate) && environment.IsDevelopment())
            candidate = "http://localhost:5001";

        return candidate?.Trim().TrimEnd('/');
    }

    private static bool TryValidateCandidateUri(
        string? candidate,
        IHostEnvironment environment,
        out string baseUrl)
    {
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

    private static string? MatchTrustedPublicHost(IConfiguration configuration, string requestHost)
    {
        foreach (var rawAllowed in EnumerateTrustedHosts(configuration))
        {
            var normalized = NormalizeTrustedHostname(rawAllowed);
            if (!string.IsNullOrEmpty(normalized) &&
                string.Equals(normalized, requestHost, StringComparison.OrdinalIgnoreCase))
            {
                // Return the configuration-owned string rather than request-supplied input.
                return normalized;
            }
        }

        return null;
    }

    private static IEnumerable<string?> EnumerateTrustedHosts(IConfiguration configuration)
    {
        foreach (var sectionKey in new[] { "App:AllowedPublicHosts", "ClientApp:AllowedHosts" })
        {
            var directValue = configuration[sectionKey];
            if (!string.IsNullOrWhiteSpace(directValue))
            {
                foreach (var token in directValue.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    yield return token;
            }

            foreach (var child in configuration.GetSection(sectionKey).GetChildren())
            {
                if (!string.IsNullOrWhiteSpace(child.Value))
                {
                    foreach (var token in child.Value.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                        yield return token;
                }
            }
        }

        yield return configuration["App:CanonicalHost"];
        yield return TryExtractHttpsHost(configuration["App:PublicBaseUrl"]);
        yield return TryExtractHttpsHost(configuration["ClientApp:PublicBaseUrl"]);
        yield return TryExtractHttpsHost(configuration["Admin:PublicBaseUrl"]);
        yield return TryExtractHttpsHost(configuration["App:BaseUrl"]);
        yield return Environment.GetEnvironmentVariable("WEBSITE_HOSTNAME");
    }

    private static string? TryExtractHost(string? rawUri) =>
        Uri.TryCreate(rawUri, UriKind.Absolute, out var uri) ? uri.Host : null;

    private static string? TryExtractHttpsHost(string? rawUri) =>
        Uri.TryCreate(rawUri, UriKind.Absolute, out var uri) &&
        string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
        uri.IsDefaultPort
            ? uri.Host
            : null;

    private static string? NormalizeTrustedHostname(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        var trimmed = value.Trim().TrimEnd('.');
        if (trimmed.Contains('/') || trimmed.Contains(':') || trimmed.Contains('@') || trimmed.Contains('?'))
            return null;

        var hostType = Uri.CheckHostName(trimmed);
        return hostType is UriHostNameType.Dns or UriHostNameType.IPv4
            ? trimmed.ToLowerInvariant()
            : null;
    }

    private static string? FirstNonEmpty(params string?[] candidates)
    {
        foreach (var candidate in candidates)
        {
            if (!string.IsNullOrWhiteSpace(candidate))
                return candidate;
        }

        return null;
    }
}
