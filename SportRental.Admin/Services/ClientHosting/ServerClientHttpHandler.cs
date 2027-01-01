using System.Globalization;
using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.JSInterop;
using SportRental.Admin.Api;
using SportRental.Infrastructure.Data;

namespace SportRental.Admin.Services.ClientHosting;

/// <summary>
/// Unified .NET 11 Blazor Web App HTTP handler for <c>SportRental.Client</c> components running on the server:
/// - During Static SSR and <c>InteractiveAuto</c> Pass 1 Prerender, executes public read queries directly in-process
///   (zero TCP loopback, zero 127.0.0.1 rate-limit consumption, works identically in Kestrel and WebApplicationFactory).
/// - During <c>InteractiveAuto</c> Pass 2 Server circuit (while WASM caches in the background), delegates requests
///   to <c>window.srBrowserFetch</c> inside the user's browser so HttpOnly cookies (<c>__Host-sr_access_token</c>)
///   and per-IP rate limits behave identically to WebAssembly.
/// </summary>
public sealed class ServerClientHttpHandler : HttpMessageHandler
{
    private readonly IJSRuntime _jsRuntime;
    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly IServiceProvider _serviceProvider;
    private readonly IHttpClientFactory _httpClientFactory;

    public ServerClientHttpHandler(
        IJSRuntime jsRuntime,
        IHttpContextAccessor httpContextAccessor,
        IServiceProvider serviceProvider,
        IHttpClientFactory httpClientFactory)
    {
        _jsRuntime = jsRuntime;
        _httpContextAccessor = httpContextAccessor;
        _serviceProvider = serviceProvider;
        _httpClientFactory = httpClientFactory;
    }

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        var httpContext = _httpContextAccessor.HttpContext;
        if (IsExternalHttpsUri(request.RequestUri, httpContext))
        {
            using var outboundClient = _httpClientFactory.CreateClient();
            using var cloned = await CloneOutboundRequestAsync(request, cancellationToken);
            return await outboundClient.SendAsync(cloned, cancellationToken);
        }

        var isStaticSsrOrPrerender = httpContext is not null && !httpContext.WebSockets.IsWebSocketRequest;

        if (!isStaticSsrOrPrerender)
        {
            var browserResponse = await TrySendViaBrowserFetchAsync(request, cancellationToken);
            if (browserResponse is not null)
                return browserResponse;
        }

        return await DispatchInProcessSsrReadAsync(request, httpContext, cancellationToken);
    }

    private static bool IsExternalHttpsUri(Uri? uri, HttpContext? httpContext)
    {
        if (uri is null || !uri.IsAbsoluteUri || uri.Scheme != Uri.UriSchemeHttps)
            return false;

        if (string.Equals(uri.Host, "rentspot.local", StringComparison.OrdinalIgnoreCase))
            return false;

        var activeHost = httpContext?.Request.Host.Host;
        if (!string.IsNullOrWhiteSpace(activeHost) &&
            string.Equals(uri.Host, activeHost, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return true;
    }

    private static async Task<HttpRequestMessage> CloneOutboundRequestAsync(
        HttpRequestMessage source,
        CancellationToken ct)
    {
        var clone = new HttpRequestMessage(source.Method, source.RequestUri);
        foreach (var header in source.Headers)
            clone.Headers.TryAddWithoutValidation(header.Key, header.Value);

        if (source.Content is not null)
        {
            var payload = await source.Content.ReadAsByteArrayAsync(ct);
            clone.Content = new ByteArrayContent(payload);
            foreach (var header in source.Content.Headers)
                clone.Content.Headers.TryAddWithoutValidation(header.Key, header.Value);
        }

        return clone;
    }

    private async Task<HttpResponseMessage?> TrySendViaBrowserFetchAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        try
        {
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var header in request.Headers)
                headers[header.Key] = string.Join(", ", header.Value);

            string? body = null;
            if (request.Content is not null)
            {
                foreach (var header in request.Content.Headers)
                    headers[header.Key] = string.Join(", ", header.Value);

                body = await request.Content.ReadAsStringAsync(cancellationToken);
            }

            var pathAndQuery = request.RequestUri is null
                ? "/"
                : request.RequestUri.IsAbsoluteUri
                    ? request.RequestUri.PathAndQuery
                    : request.RequestUri.OriginalString;

            var fetchResult = await _jsRuntime.InvokeAsync<BrowserFetchResponse>(
                "window.srBrowserFetch",
                cancellationToken,
                new
                {
                    url = pathAndQuery,
                    method = request.Method.Method,
                    headers,
                    body
                });

            var statusCode = fetchResult.Status is >= 100 and <= 599
                ? (HttpStatusCode)fetchResult.Status
                : HttpStatusCode.InternalServerError;

            var mediaType = ExtractMediaType(fetchResult.ContentType);
            var response = new HttpResponseMessage(statusCode)
            {
                ReasonPhrase = string.IsNullOrWhiteSpace(fetchResult.StatusText) ? null : fetchResult.StatusText,
                Content = new StringContent(fetchResult.Body ?? string.Empty, Encoding.UTF8, mediaType)
            };

            if (!string.IsNullOrWhiteSpace(fetchResult.Location) &&
                Uri.TryCreate(fetchResult.Location, UriKind.RelativeOrAbsolute, out var locationUri))
            {
                response.Headers.Location = locationUri;
            }

            return response;
        }
        catch (Exception ex) when (ex is InvalidOperationException or JSDisconnectedException or JSException)
        {
            return null;
        }
    }

    private async Task<HttpResponseMessage> DispatchInProcessSsrReadAsync(
        HttpRequestMessage request,
        HttpContext? activeHttpContext,
        CancellationToken ct)
    {
        if (request.Method != HttpMethod.Get)
        {
            return CreateJsonResponse(HttpStatusCode.MethodNotAllowed, new { error = "Static SSR supports GET only." });
        }

        var path = (request.RequestUri?.IsAbsoluteUri == true
            ? request.RequestUri.AbsolutePath
            : request.RequestUri?.OriginalString.Split('?', 2)[0] ?? "/").TrimEnd('/');
        if (string.IsNullOrEmpty(path))
            path = "/";

        var queryString = request.RequestUri?.IsAbsoluteUri == true
            ? request.RequestUri.Query
            : request.RequestUri?.OriginalString.Contains('?') == true
                ? "?" + request.RequestUri.OriginalString.Split('?', 2)[1]
                : string.Empty;
        var query = QueryHelpers.ParseQuery(queryString);

        await using var scope = _serviceProvider.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var dbFactory = sp.GetRequiredService<IDbContextFactory<ApplicationDbContext>>();
        var config = sp.GetRequiredService<IConfiguration>();

        var syntheticContext = BuildSyntheticHttpContext(sp, activeHttpContext, request, path, queryString);

        IResult? result = null;

        if (string.Equals(path, "/api/legal/info", StringComparison.OrdinalIgnoreCase))
        {
            result = Results.Ok(Endpoints.BuildLegalInfo(config));
        }
        else if (string.Equals(path, "/api/auth/providers", StringComparison.OrdinalIgnoreCase))
        {
            var signInManager = sp.GetRequiredService<SignInManager<ApplicationUser>>();
            result = await Endpoints.GetAuthProvidersResultAsync(signInManager);
        }
        else if (string.Equals(path, "/api/auth/me", StringComparison.OrdinalIgnoreCase))
        {
            if (activeHttpContext is null)
                return new HttpResponseMessage(HttpStatusCode.Unauthorized);

            var jwtAuth = await activeHttpContext.AuthenticateAsync(JwtBearerDefaults.AuthenticationScheme);
            var user = jwtAuth.Succeeded ? jwtAuth.Principal : null;
            if (user?.Identity?.IsAuthenticated != true)
                return new HttpResponseMessage(HttpStatusCode.Unauthorized);

            var email = user.FindFirstValue(ClaimTypes.Email) ?? user.Identity.Name;
            if (string.IsNullOrWhiteSpace(email))
                return new HttpResponseMessage(HttpStatusCode.Unauthorized);

            return CreateJsonResponse(HttpStatusCode.OK, new
            {
                Id = user.FindFirstValue(ClaimTypes.NameIdentifier),
                Email = email,
                TenantId = Guid.TryParse(user.FindFirstValue("tenant-id"), out var tid) ? tid : (Guid?)null,
                CustomerId = Guid.TryParse(user.FindFirstValue("customer-id"), out var cid) ? cid : (Guid?)null,
                Roles = user.FindAll(ClaimTypes.Role).Select(c => c.Value).ToArray()
            });
        }
        else if (string.Equals(path, "/api/products/locations", StringComparison.OrdinalIgnoreCase))
        {
            var filters = new Endpoints.CatalogFilters(
                ReadString(query, "search"), ReadString(query, "category"),
                ReadString(query, "city"), ReadString(query, "voivodeship"),
                ReadString(query, "tenant"), ReadGuid(query, "tenantId"),
                ReadDecimal(query, "minPrice"), ReadDecimal(query, "maxPrice"),
                ReadBool(query, "available"));
            result = await Endpoints.GetCatalogMapResultAsync(
                syntheticContext.Request, dbFactory, filters, ReadString(query, "pickup"), ReadString(query, "returnAt"), ct);
        }
        else if (string.Equals(path, "/api/products/lookup", StringComparison.OrdinalIgnoreCase))
        {
            result = await Endpoints.GetCartProductsAsync(syntheticContext.Request, dbFactory, ReadString(query, "ids"), ct);
        }
        else if (string.Equals(path, "/api/goods", StringComparison.OrdinalIgnoreCase))
        {
            var ids = query.TryGetValue("ids", out var values)
                ? values.Select(value => Guid.TryParse(value, out var id) ? id : Guid.Empty).Where(id => id != Guid.Empty).ToArray() : null;
            result = await Endpoints.GetGoodsAsync(dbFactory, ReadGuid(query, "tenantId"), ids, ReadString(query, "search"), ReadInt(query, "take"), ct);
        }
        else if (string.Equals(path, "/api/products/facets", StringComparison.OrdinalIgnoreCase))
        {
            result = await Endpoints.GetProductFacetsResultAsync(dbFactory, ct);
        }
        else if (string.Equals(path, "/api/products", StringComparison.OrdinalIgnoreCase))
        {
            result = await Endpoints.GetProductsResultAsync(
                syntheticContext.Request,
                dbFactory,
                ReadInt(query, "page"),
                ReadInt(query, "pageSize"),
                ReadString(query, "search"),
                ReadString(query, "category"),
                ReadString(query, "city"),
                ReadString(query, "voivodeship"),
                ReadString(query, "tenant"),
                ReadGuid(query, "tenantId"),
                ReadDecimal(query, "minPrice"),
                ReadDecimal(query, "maxPrice"),
                ReadBool(query, "available"),
                ReadString(query, "sort"),
                ReadDouble(query, "userLat"),
                ReadDouble(query, "userLon"),
                ReadString(query, "pickup"),
                ReadString(query, "returnAt"),
                ct);
        }
        else if (path.StartsWith("/api/products/", StringComparison.OrdinalIgnoreCase) &&
                 Guid.TryParse(path["/api/products/".Length..], out var productId))
        {
            result = await Endpoints.GetProductByIdResultAsync(
                syntheticContext.Request, dbFactory, productId, ct,
                ReadString(query, "pickup"), ReadString(query, "returnAt"),
                ReadBool(query, "alternatives") == true, ReadBool(query, "hourly") == true);
        }
        else if (string.Equals(path, "/api/tenants/locations", StringComparison.OrdinalIgnoreCase))
        {
            result = await Endpoints.GetTenantLocationsResultAsync(dbFactory, ct, ReadGuid(query, "tenantId"));
        }
        else if (string.Equals(path, "/api/tenants", StringComparison.OrdinalIgnoreCase))
        {
            result = await Endpoints.GetTenantsResultAsync(dbFactory, ct);
        }
        else if (string.Equals(path, "/api/reviews/summary", StringComparison.OrdinalIgnoreCase))
        {
            result = await Endpoints.GetReviewSummaryResultAsync(dbFactory, ct);
        }
        else if (string.Equals(path, "/api/reviews", StringComparison.OrdinalIgnoreCase))
        {
            result = await Endpoints.GetReviewsResultAsync(
                dbFactory,
                ReadInt(query, "page"),
                ReadInt(query, "pageSize"),
                ct);
        }
        else if (path.StartsWith("/api/tenants/", StringComparison.OrdinalIgnoreCase))
        {
            var suffix = path["/api/tenants/".Length..];
            if (suffix.EndsWith("/reviews/summary", StringComparison.OrdinalIgnoreCase) &&
                Guid.TryParse(suffix[..^"/reviews/summary".Length], out var summaryTenantId))
            {
                result = await Endpoints.GetTenantReviewSummaryResultAsync(dbFactory, summaryTenantId, ct);
            }
            else if (suffix.EndsWith("/reviews", StringComparison.OrdinalIgnoreCase) &&
                     Guid.TryParse(suffix[..^"/reviews".Length], out var reviewsTenantId))
            {
                result = await Endpoints.GetTenantReviewsResultAsync(
                    dbFactory,
                    reviewsTenantId,
                    ReadInt(query, "page"),
                    ReadInt(query, "pageSize"),
                    ct);
            }
        }
        else if (string.Equals(path, "/api/my-rentals", StringComparison.OrdinalIgnoreCase))
        {
            // Authenticated rentals hydrate once interactive or empty during anonymous prerender
            if (activeHttpContext?.User?.Identity?.IsAuthenticated != true)
                return new HttpResponseMessage(HttpStatusCode.Unauthorized);

            return CreateJsonResponse(HttpStatusCode.OK, Array.Empty<object>());
        }
        else if (string.Equals(path, "/api/customers/by-email", StringComparison.OrdinalIgnoreCase) ||
                 (path.StartsWith("/api/customers/", StringComparison.OrdinalIgnoreCase) &&
                  Guid.TryParse(path["/api/customers/".Length..], out _)))
        {
            if (activeHttpContext is null)
                return new HttpResponseMessage(HttpStatusCode.Unauthorized);

            ClaimsPrincipal? user = null;
            var jwtAuth = await activeHttpContext.AuthenticateAsync(JwtBearerDefaults.AuthenticationScheme);
            if (jwtAuth.Succeeded && jwtAuth.Principal?.Identity?.IsAuthenticated == true)
            {
                user = jwtAuth.Principal;
            }
            else if (activeHttpContext.User?.Identity?.IsAuthenticated == true)
            {
                user = activeHttpContext.User;
            }

            if (user?.Identity?.IsAuthenticated != true)
                return new HttpResponseMessage(HttpStatusCode.Unauthorized);

            var isAdmin = user.IsInRole("SuperAdmin") || user.IsInRole("Owner") || user.IsInRole("Employee");
            var isSuperAdmin = user.IsInRole("SuperAdmin");
            var tenantId = Guid.TryParse(user.FindFirstValue("tenant-id"), out var tid) ? tid : Guid.Empty;
            var claimedId = Guid.TryParse(user.FindFirstValue("customer-id"), out var cid) && cid != Guid.Empty
                ? cid
                : (Guid?)null;
            var claimedEmail = user.FindFirstValue(ClaimTypes.Email)?.Trim();

            await using var db = await dbFactory.CreateDbContextAsync(ct);
            SportRental.Infrastructure.Domain.Customer? entity = null;

            if (string.Equals(path, "/api/customers/by-email", StringComparison.OrdinalIgnoreCase))
            {
                var requestedEmail = ReadString(query, "email")?.Trim();
                if (string.IsNullOrWhiteSpace(requestedEmail))
                    return new HttpResponseMessage(HttpStatusCode.NotFound);

                var lower = requestedEmail.ToLowerInvariant();
                if (!isAdmin)
                {
                    if (!claimedId.HasValue ||
                        string.IsNullOrWhiteSpace(claimedEmail) ||
                        !string.Equals(lower, claimedEmail, StringComparison.OrdinalIgnoreCase))
                    {
                        return new HttpResponseMessage(HttpStatusCode.NotFound);
                    }

                    entity = await db.Customers.IgnoreQueryFilters().AsNoTracking()
                        .FirstOrDefaultAsync(c => c.Id == claimedId.Value, ct);
                }
                else
                {
                    if (!isSuperAdmin && tenantId == Guid.Empty)
                        return new HttpResponseMessage(HttpStatusCode.Forbidden);

                    var adminQuery = db.Customers.IgnoreQueryFilters().AsNoTracking()
                        .Where(c => c.Email != null && c.Email.ToLower() == lower);
                    if (tenantId != Guid.Empty)
                    {
                        adminQuery = adminQuery.Where(c => c.TenantId == tenantId ||
                            db.Rentals.IgnoreQueryFilters()
                                .Any(r => r.CustomerId == c.Id && r.TenantId == tenantId));
                    }

                    entity = await adminQuery.FirstOrDefaultAsync(ct);
                }
            }
            else if (Guid.TryParse(path["/api/customers/".Length..], out var requestedCustomerId))
            {
                if (!isAdmin && claimedId != requestedCustomerId)
                {
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                }

                if (isAdmin && !isSuperAdmin && tenantId == Guid.Empty)
                    return new HttpResponseMessage(HttpStatusCode.Forbidden);

                var idQuery = db.Customers.IgnoreQueryFilters().AsNoTracking()
                    .Where(c => c.Id == requestedCustomerId);
                if (isAdmin && !isSuperAdmin)
                {
                    idQuery = idQuery.Where(c => c.TenantId == tenantId ||
                        db.Rentals.IgnoreQueryFilters()
                            .Any(r => r.CustomerId == c.Id && r.TenantId == tenantId));
                }

                entity = await idQuery.FirstOrDefaultAsync(ct);
            }

            if (entity is null)
                return new HttpResponseMessage(HttpStatusCode.NotFound);

            return CreateJsonResponse(HttpStatusCode.OK, new SportRental.Shared.Models.CustomerDto
            {
                Id = entity.Id,
                FullName = entity.FullName,
                Email = entity.Email ?? string.Empty,
                PhoneNumber = entity.PhoneNumber ?? string.Empty,
                Address = entity.Address,
                DocumentNumber = entity.DocumentNumber,
                CompanyName = entity.CompanyName,
                Nip = entity.Nip,
                Notes = isAdmin ? entity.Notes : null
            });
        }

        if (result is null)
        {
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        await result.ExecuteAsync(syntheticContext);
        syntheticContext.Response.Body.Position = 0;
        using var reader = new StreamReader(syntheticContext.Response.Body, Encoding.UTF8, leaveOpen: true);
        var payload = await reader.ReadToEndAsync(ct);

        var status = syntheticContext.Response.StatusCode is >= 100 and <= 599
            ? (HttpStatusCode)syntheticContext.Response.StatusCode
            : HttpStatusCode.OK;
        var contentType = ExtractMediaType(syntheticContext.Response.ContentType);

        return new HttpResponseMessage(status)
        {
            Content = new StringContent(payload, Encoding.UTF8, contentType)
        };
    }

    private static DefaultHttpContext BuildSyntheticHttpContext(
        IServiceProvider sp,
        HttpContext? activeHttpContext,
        HttpRequestMessage request,
        string path,
        string queryString)
    {
        var ctx = new DefaultHttpContext
        {
            RequestServices = sp
        };
        ctx.Request.Method = HttpMethods.Get;
        ctx.Request.Scheme = activeHttpContext?.Request.Scheme ?? "https";
        ctx.Request.Host = activeHttpContext?.Request.Host is { HasValue: true } host
            ? host
            : new HostString("localhost");
        ctx.Request.Path = path;
        ctx.Request.QueryString = new QueryString(queryString);
        if (request.Headers.TryGetValues("X-Tenant-Id", out var tenantHeaders))
            ctx.Request.Headers["X-Tenant-Id"] = tenantHeaders.FirstOrDefault();

        ctx.Response.Body = new MemoryStream();
        return ctx;
    }

    private static HttpResponseMessage CreateJsonResponse<T>(HttpStatusCode status, T value)
    {
        var json = JsonSerializer.Serialize(value, JsonSerializerOptions.Web);
        return new HttpResponseMessage(status)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
    }

    private static string ExtractMediaType(string? contentType)
    {
        if (string.IsNullOrWhiteSpace(contentType))
            return "application/json";

        var semi = contentType.IndexOf(';');
        return (semi >= 0 ? contentType[..semi] : contentType).Trim();
    }

    private static string? ReadString(Dictionary<string, Microsoft.Extensions.Primitives.StringValues> q, string key) =>
        q.TryGetValue(key, out var val) && !string.IsNullOrWhiteSpace(val.ToString()) ? val.ToString() : null;

    private static int? ReadInt(Dictionary<string, Microsoft.Extensions.Primitives.StringValues> q, string key) =>
        int.TryParse(ReadString(q, key), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : null;

    private static decimal? ReadDecimal(Dictionary<string, Microsoft.Extensions.Primitives.StringValues> q, string key) =>
        decimal.TryParse(ReadString(q, key), NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed) ? parsed : null;

    private static double? ReadDouble(Dictionary<string, Microsoft.Extensions.Primitives.StringValues> q, string key) =>
        double.TryParse(ReadString(q, key), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) ? parsed : null;

    private static bool? ReadBool(Dictionary<string, Microsoft.Extensions.Primitives.StringValues> q, string key) =>
        bool.TryParse(ReadString(q, key), out var parsed) ? parsed : null;

    private static Guid? ReadGuid(Dictionary<string, Microsoft.Extensions.Primitives.StringValues> q, string key) =>
        Guid.TryParse(ReadString(q, key), out var parsed) ? parsed : null;

    private sealed class BrowserFetchResponse
    {
        public int Status { get; set; }
        public string? StatusText { get; set; }
        public string? ContentType { get; set; }
        public string? Location { get; set; }
        public string? Body { get; set; }
    }
}
