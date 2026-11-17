using System.Diagnostics;
using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using SportRental.Admin.Services.Demo;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Tenancy;
using Ziarno;
using Ziarno.Budgets;
using Ziarno.Extraction;
using Ziarno.Polish;
using AiChatMessage = Microsoft.Extensions.AI.ChatMessage;

namespace SportRental.Admin.Services.Ai;

/// <summary>
/// AI-asystent dodawania produktu oparty na <c>Ziarno 0.1.0-eduedu.50</c> (<see cref="StructuredExtraction.ExtractAsync{T}"/>):
/// czyta zdjęcia sprzętu do typowanego schematu JSON (<see cref="ProductSuggestionJsonContext"/>), waliduje pola i zakresy
/// cenowe przez <see cref="ExtractionChecks"/>, automatycznie ponawia próbę z podniesionym limitem tokenów przy obcięciu
/// (<see cref="ExtractionOptions.MaxOutputTokensAfterTruncation"/>) oraz zasięga niezależnej drugiej opinii drugiego zadania
/// przy uwagach walidacji. Zawsze działa w trybie propozycji (<c>Suggest</c>).
/// </summary>
public interface IProductAiAssistant
{
    /// <summary>
    /// Zwraca propozycję wypełnienia formularza produktu na podstawie 1–N zdjęć (surowe bajty pliku jpg/png/webp).
    /// </summary>
    Task<ProductSuggestion> GenerateFromImagesAsync(
        IReadOnlyList<(byte[] Data, string ContentType)> images,
        string? userHint = null,
        CancellationToken ct = default);

    /// <summary>
    /// Zwraca propozycję wypełnienia formularza produktu z jawnym podmiotem rozliczeniowym (np. z obwodu Blazor Server).
    /// </summary>
    Task<ProductSuggestion> GenerateFromImagesAsync(
        IReadOnlyList<(byte[] Data, string ContentType)> images,
        string? userHint,
        Guid? callerTenantId,
        string? callerUserId,
        CancellationToken ct = default) =>
        GenerateFromImagesAsync(images, userHint, ct);
}

public record ProductSuggestion(
    string Name,
    string Description,
    string Category,
    string? Producer,
    string? Model,
    decimal? DailyPriceLow,
    decimal? DailyPriceHigh,
    decimal? HourlyPriceLow,
    decimal? HourlyPriceHigh,
    string? PricingRationale)
{
    /// <summary>Ewentualne ostrzeżenia walidacji odczytu strukturalnego Ziarno (np. szeroki rozrzut widełek).</summary>
    public IReadOnlyList<string> ValidationWarnings { get; init; } = [];
}

public sealed class ProductSuggestionPayload
{
    public string? Name { get; set; }
    public string? Description { get; set; }
    public string? Category { get; set; }
    public string? Producer { get; set; }
    public string? Model { get; set; }
    public decimal? DailyPriceLow { get; set; }
    public decimal? DailyPriceHigh { get; set; }
    public decimal? HourlyPriceLow { get; set; }
    public decimal? HourlyPriceHigh { get; set; }
    public string? PricingRationale { get; set; }
}

[JsonSourceGenerationOptions(
    PropertyNameCaseInsensitive = true,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    NumberHandling = JsonNumberHandling.AllowReadingFromString)]
[JsonSerializable(typeof(ProductSuggestionPayload))]
public partial class ProductSuggestionJsonContext : JsonSerializerContext;

public class ProductAiAssistant : IProductAiAssistant
{
    private static readonly HashSet<string> AllowedCategories = new(StringComparer.OrdinalIgnoreCase)
    {
        "Rowery", "Kajaki", "SUP", "Narty", "Snowboard", "Buty", "Kaski", "Akcesoria", "Inne"
    };

    private static readonly string SystemPrompt = """
        Jesteś asystentem właściciela wypożyczalni sprzętu sportowego w Polsce.
        Na podstawie zdjęć ZIDENTYFIKUJ sprzęt i wygeneruj propozycję do bazy produktów.

        Wymagania:
        - Nazwa: krótka i konkretna, np. "Rower MTB Trek Marlin 6" lub "Kajak 2-osobowy Pelican Argo 100"
        - Opis: 2-4 zdania marketingowe po polsku, podkreśl typ, przeznaczenie, kluczowe cechy widoczne na zdjęciach
        - Kategoria: jedno z: "Rowery", "Kajaki", "SUP", "Narty", "Snowboard", "Buty", "Kaski", "Akcesoria", "Inne"
        - Producer + Model: tylko gdy WIDAĆ na zdjęciu (etykieta, naklejka, charakterystyczne logo). Inaczej null.
        - Ceny w PLN: dailyPriceLow/High to widełki ceny za dobę. Bazuj na realiach polskiego rynku wynajmu sportowego:
          * Rowery turystyczne/MTB: 40-100 zł/dzień
          * Rowery elektryczne: 100-200 zł/dzień
          * Kajaki: 80-150 zł/dzień
          * SUP-y: 70-130 zł/dzień
          * Narty kompletne: 80-180 zł/dzień
          * Buty/kaski/akcesoria: 15-50 zł/dzień
          * Sprzęt premium (carbon, profesjonalny): +50-100%
        - HourlyPrice: tylko gdy sprzęt nadaje się do wynajmu godzinowego (rowery miejskie, SUP, kajaki). Bazuj 1/8 do 1/5 ceny dziennej.
        - pricingRationale: 1 zdanie uzasadnienia tej ceny (np. "Sprzęt średniego segmentu, częsta wypożyczalnia weekendowa").

        Zwróć WYŁĄCZNIE JSON zgodny ze schematem pól: name, description, category, producer, model, dailyPriceLow, dailyPriceHigh, hourlyPriceLow, hourlyPriceHigh, pricingRationale.
        """ + "\n\n" + PolishStyle.GenderNeutral;

    private readonly IZiarno _ziarno;
    private readonly ZiarnoAiAvailability _availability;
    private readonly ILogger<ProductAiAssistant> _logger;
    private readonly ITenantProvider? _tenantProvider;
    private readonly IHttpContextAccessor? _httpContextAccessor;
    private readonly IDemoGuard? _demoGuard;
    private readonly IDbContextFactory<ApplicationDbContext>? _dbFactory;
    private readonly AuthenticationStateProvider? _authStateProvider;

    public ProductAiAssistant(
        IZiarno ziarno,
        ZiarnoAiAvailability availability,
        ILogger<ProductAiAssistant> logger,
        ITenantProvider? tenantProvider = null,
        IHttpContextAccessor? httpContextAccessor = null,
        IDemoGuard? demoGuard = null,
        IDbContextFactory<ApplicationDbContext>? dbFactory = null,
        AuthenticationStateProvider? authStateProvider = null)
    {
        _ziarno = ziarno;
        _availability = availability;
        _logger = logger;
        _tenantProvider = tenantProvider;
        _httpContextAccessor = httpContextAccessor;
        _demoGuard = demoGuard;
        _dbFactory = dbFactory;
        _authStateProvider = authStateProvider;
    }

    public static List<AiChatMessage> BuildMessages(
        IReadOnlyList<(byte[] Data, string ContentType)> images,
        string? userHint)
    {
        if (images.Count == 0)
            throw new ArgumentException("Co najmniej jedno zdjęcie wymagane.", nameof(images));

        var capped = images.Count > 6 ? images.Take(6).ToList() : images;
        var userText = string.IsNullOrWhiteSpace(userHint)
            ? "Opisz sprzęt na zdjęciach i zaproponuj cenę."
            : $"Opisz sprzęt na zdjęciach i zaproponuj cenę. Dodatkowy kontekst od właściciela: {userHint}";

        var contents = new List<AIContent>(capped.Count + 1)
        {
            new TextContent(userText)
        };
        foreach (var (data, contentType) in capped)
        {
            contents.Add(new DataContent(data, string.IsNullOrWhiteSpace(contentType) ? "image/jpeg" : contentType));
        }

        return
        [
            new AiChatMessage(ChatRole.System, SystemPrompt),
            new AiChatMessage(ChatRole.User, contents)
        ];
    }

    public static ChatOptions BuildChatOptions() => new()
    {
        Temperature = null,
        ResponseFormat = ChatResponseFormat.Json
    };

    public static IReadOnlyList<ExtractionIssue> ValidateSuggestion(ProductSuggestionPayload payload)
    {
        var issues = new List<ExtractionIssue>();
        issues.AddRange(ExtractionChecks.Required("name", payload.Name, "nazwa sprzętu"));
        issues.AddRange(ExtractionChecks.Required("description", payload.Description, "opis sprzętu"));
        issues.AddRange(ExtractionChecks.Required("category", payload.Category, "kategoria sprzętu"));

        if (!string.IsNullOrWhiteSpace(payload.Category) && !AllowedCategories.Contains(payload.Category.Trim()))
        {
            issues.Add(new ExtractionIssue(
                "category",
                $"Kategoria „{payload.Category}” jest spoza dozwolonego słownika katalogu.",
                IssueLevel.Warning));
        }

        if (payload.DailyPriceLow is <= 0m || payload.DailyPriceHigh is <= 0m)
        {
            issues.Add(new ExtractionIssue(
                "dailyPrice",
                "Cena dobowa musi być dodatnia.",
                IssueLevel.Error));
        }
        else if (payload.DailyPriceLow.HasValue && payload.DailyPriceHigh.HasValue && payload.DailyPriceHigh.Value < payload.DailyPriceLow.Value)
        {
            issues.Add(new ExtractionIssue(
                "dailyPrice",
                FormattableString.Invariant($"Górna granica ceny dobowej ({payload.DailyPriceHigh:0.##}) jest niższa od dolnej ({payload.DailyPriceLow:0.##})."),
                IssueLevel.Error));
        }
        else if (payload.DailyPriceHigh is > 10_000m)
        {
            issues.Add(new ExtractionIssue(
                "dailyPriceHigh",
                "Zaproponowana cena dobowa przekracza 10 000 PLN — zweryfikuj wycenę przed zapisem.",
                IssueLevel.Warning));
        }

        if (payload.HourlyPriceLow.HasValue && payload.HourlyPriceHigh.HasValue && payload.HourlyPriceHigh.Value < payload.HourlyPriceLow.Value)
        {
            issues.Add(new ExtractionIssue(
                "hourlyPrice",
                "Górna granica stawki godzinowej jest niższa od dolnej.",
                IssueLevel.Error));
        }

        return issues;
    }

    public static ProductSuggestion ParseSuggestion(string raw)
    {
        try
        {
            var payload = JsonSerializer.Deserialize(raw, ProductSuggestionJsonContext.Default.ProductSuggestionPayload)
                ?? throw new JsonException("Pusty dokument JSON.");
            return MapPayload(payload, ValidateSuggestion(payload));
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException("AI zwróciło nieprawidłową odpowiedź. Spróbuj ponownie.", ex);
        }
    }

    public Task<ProductSuggestion> GenerateFromImagesAsync(
        IReadOnlyList<(byte[] Data, string ContentType)> images,
        string? userHint = null,
        CancellationToken ct = default) =>
        GenerateFromImagesAsync(images, userHint, callerTenantId: null, callerUserId: null, ct);

    public async Task<ProductSuggestion> GenerateFromImagesAsync(
        IReadOnlyList<(byte[] Data, string ContentType)> images,
        string? userHint,
        Guid? callerTenantId,
        string? callerUserId,
        CancellationToken ct = default)
    {
        if (images.Count == 0)
            throw new ArgumentException("Co najmniej jedno zdjęcie wymagane.", nameof(images));

        var resolvedSubject = LlmBudget.Subject ?? await TryResolveAmbientSubjectAsync(callerTenantId, callerUserId).ConfigureAwait(false);
        var effectiveTenantId = callerTenantId is { } explicitTid && explicitTid != Guid.Empty
            ? explicitTid
            : (Guid.TryParse(resolvedSubject?.Tenant, out var parsedTid) ? parsedTid : (Guid?)null);

        if (await IsDemoTenantFailClosedAsync(effectiveTenantId, ct).ConfigureAwait(false))
        {
            throw new InvalidOperationException("Tryb demo: automatyczna analiza zdjęć AI jest wyłączona w piaskownicy demonstracyjnej.");
        }

        if (!_availability.IsConfigured)
            throw new InvalidOperationException("Asystent AI nie jest skonfigurowany dla tego środowiska.");

        using var budgetScope = LlmBudget.Subject is null && resolvedSubject is not null
            ? LlmBudget.For(resolvedSubject)
            : null;
        using var operationScope = AiOperationScope.Begin("product-vision-extract", version: "ziarno-50-v1");

        var messages = BuildMessages(images, userHint);
        var extractionOptions = new ExtractionOptions
        {
            Tasks =
            [
                SportRentalZiarnoConfiguration.ProductVisionTask,
                SportRentalZiarnoConfiguration.ProductVisionSecondOpinionTask
            ],
            ChatOptions = new ChatOptions
            {
                Temperature = null
            },
            MaxOutputTokensAfterTruncation = 8192
        };

        var sw = Stopwatch.StartNew();
        ExtractionResult<ProductSuggestionPayload> result;
        try
        {
            result = await _ziarno.ExtractAsync<ProductSuggestionPayload>(
                messages,
                ValidateSuggestion,
                ProductSuggestionJsonContext.Default.Options,
                extractionOptions,
                ct).ConfigureAwait(false);
        }
        catch (LlmException ex) when (ex.Kind == LlmErrorKind.BudgetExceeded)
        {
            _logger.LogWarning("ProductAi: przekroczono budżet AI ({Counter})", ex.Budget?.Counter);
            throw new InvalidOperationException(ZiarnoBudgetMessages.FormatPolishMessage(ex), ex);
        }
        catch (LlmException ex)
        {
            _logger.LogError(ex, "ProductAi: błąd dostawcy Ziarno ({Kind})", ex.Kind);
            throw new InvalidOperationException("Usługa analizy zdjęć AI jest chwilowo niedostępna. Spróbuj za chwilę.", ex);
        }
        sw.Stop();

        _logger.LogInformation(
            "ProductAi: {Images} zdjęć → {Attempts} prób (koszt={Cost} USD, truncated={Truncated}) w {Ms}ms",
            Math.Min(images.Count, 6),
            result.Attempts.Count,
            result.Cost,
            result.OutputTruncated,
            sw.ElapsedMilliseconds);

        if (result.Value is null || result.HasErrors)
        {
            var errSummary = string.Join("; ", result.Issues.Select(i => i.Message));
            _logger.LogWarning("ProductAi: ekstrakcja zakończona błędami walidacji ({Summary})", errSummary);
            if (result.OutputTruncated && result.Value is null)
            {
                throw new InvalidOperationException("Odpowiedź modelu AI została ucięta limitem tokenów wyjścia. Spróbuj z krótszą wskazówką.");
            }
            throw new InvalidOperationException("AI zwróciło nieprawidłową odpowiedź. Spróbuj ponownie.");
        }

        return MapPayload(result.Value, result.Issues);
    }

    private static ProductSuggestion MapPayload(ProductSuggestionPayload p, IReadOnlyList<ExtractionIssue> issues)
    {
        var category = string.IsNullOrWhiteSpace(p.Category)
            ? "Inne"
            : AllowedCategories.FirstOrDefault(c => string.Equals(c, p.Category.Trim(), StringComparison.OrdinalIgnoreCase)) ?? "Inne";

        return new ProductSuggestion(
            Name: string.IsNullOrWhiteSpace(p.Name) ? "Sprzęt" : p.Name.Trim(),
            Description: p.Description?.Trim() ?? string.Empty,
            Category: category,
            Producer: NormalizeOptional(p.Producer),
            Model: NormalizeOptional(p.Model),
            DailyPriceLow: p.DailyPriceLow,
            DailyPriceHigh: p.DailyPriceHigh,
            HourlyPriceLow: p.HourlyPriceLow,
            HourlyPriceHigh: p.HourlyPriceHigh,
            PricingRationale: NormalizeOptional(p.PricingRationale))
        {
            ValidationWarnings = issues
                .Where(i => i.Level != IssueLevel.Error)
                .Select(i => i.Message)
                .ToArray()
        };
    }

    private static string? NormalizeOptional(string? value) =>
        string.IsNullOrWhiteSpace(value) || string.Equals(value.Trim(), "null", StringComparison.OrdinalIgnoreCase)
            ? null
            : value.Trim();

    private async Task<bool> IsDemoTenantFailClosedAsync(Guid? tenantId, CancellationToken ct)
    {
        if (_demoGuard is not null)
        {
            try
            {
                if (await _demoGuard.IsCurrentTenantDemoAsync().ConfigureAwait(false))
                    return true;
            }
            catch
            {
                // Kontynuujemy weryfikację po ID tenanta w bazie poniżej.
            }
        }

        if (_dbFactory is not null && tenantId is { } tid && tid != Guid.Empty)
        {
            try
            {
                await using var db = await _dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
                var isDemo = await db.Tenants
                    .AsNoTracking()
                    .IgnoreQueryFilters()
                    .Where(t => t.Id == tid)
                    .Select(t => (bool?)t.IsDemo)
                    .FirstOrDefaultAsync(ct)
                    .ConfigureAwait(false);
                if (isDemo == true)
                    return true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "ProductAi: nie udało się zweryfikować flagi IsDemo dla tenanta {TenantId} — blokada fail-closed", tid);
                return true;
            }
        }

        return false;
    }

    private async Task<BudgetSubject?> TryResolveAmbientSubjectAsync(Guid? callerTenantId, string? callerUserId)
    {
        var tenantId = callerTenantId is { } explicitTid && explicitTid != Guid.Empty
            ? explicitTid
            : _tenantProvider?.GetCurrentTenantId();
        var userId = !string.IsNullOrWhiteSpace(callerUserId)
            ? callerUserId
            : _httpContextAccessor?.HttpContext?.User.FindFirst(ClaimTypes.NameIdentifier)?.Value;

        if ((tenantId is null || tenantId == Guid.Empty || string.IsNullOrWhiteSpace(userId)) && _authStateProvider is not null)
        {
            try
            {
#pragma warning disable BL0013
                var authState = await _authStateProvider.GetAuthenticationStateAsync().ConfigureAwait(false);
#pragma warning restore BL0013
                var principal = authState.User;
                if (principal?.Identity?.IsAuthenticated == true)
                {
                    if (string.IsNullOrWhiteSpace(userId))
                    {
                        userId = principal.FindFirst(ClaimTypes.NameIdentifier)?.Value;
                    }

                    if ((tenantId is null || tenantId == Guid.Empty) &&
                        Guid.TryParse(principal.FindFirst("tenant-id")?.Value, out var claimTid) &&
                        claimTid != Guid.Empty)
                    {
                        tenantId = claimTid;
                    }
                }
            }
            catch
            {
                // Brak aktywnego kontekstu uwierzytelniania (np. wywołanie z testu jednostkowego).
            }
        }

        if (!tenantId.HasValue || tenantId.Value == Guid.Empty)
        {
            return null;
        }

        return new BudgetSubject(tenantId.Value.ToString("D"), userId);
    }
}
