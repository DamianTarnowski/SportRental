using Microsoft.AspNetCore.Authorization;
using SportRental.Admin.Services.Auth;

namespace SportRental.Admin.Routing;

/// <summary>
/// Preserves backward compatibility for bookmarks, external links, and cached redirects
/// pointing at the legacy <c>/_client/*</c> prefix after unifying into a root-hosted
/// .NET 11 Blazor Web App (<c>InteractiveAuto</c> + Static SSR).
/// </summary>
internal static class ClientRouteRedirects
{
    internal static IEndpointRouteBuilder MapLegacyClientRouteRedirects(
        this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/_client", RedirectFromLegacyClientPrefix)
            .AllowAnonymous();
        endpoints.MapGet("/_client/{**rest}", RedirectFromLegacyClientPrefix)
            .AllowAnonymous();

        return endpoints;
    }

    internal static string BuildUnifiedClientLocation(
        PathString path,
        QueryString queryString)
    {
        var rawPath = path.Value ?? string.Empty;
        if (string.Equals(rawPath, "/_client", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(rawPath, "/_client/", StringComparison.OrdinalIgnoreCase))
        {
            return BuildUnifiedClientLocation(rest: null, queryString);
        }

        if (rawPath.StartsWith("/_client/", StringComparison.OrdinalIgnoreCase))
        {
            var afterPrefix = rawPath["/_client/".Length..];
            return BuildUnifiedClientLocation(afterPrefix, queryString);
        }

        return BuildUnifiedClientLocation(rawPath.TrimStart('/'), queryString);
    }

    internal static string BuildUnifiedClientLocation(
        string? rest,
        QueryString queryString)
    {
        var query = queryString.ToUriComponent();
        if (string.IsNullOrWhiteSpace(rest))
        {
            return $"/home{query}";
        }

        // Reject double-slash open-redirect attempts (/_client//evil.example -> rest="/evil.example"),
        // backslash tricks, or embedded scheme (https://evil.example).
        if (rest.StartsWith('/') ||
            rest.StartsWith('\\') ||
            rest.Contains("://", StringComparison.Ordinal))
        {
            return $"/home{query}";
        }

        var targetPath = SafeReturnUrl.ResolveLocal($"/{rest}", "/home");
        return $"{targetPath}{query}";
    }

    private static IResult RedirectFromLegacyClientPrefix(HttpRequest request)
    {
        var location = BuildUnifiedClientLocation(request.Path, request.QueryString);
        return Results.Redirect(location, permanent: false);
    }
}
