using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Ziarno;
using AiChatMessage = Microsoft.Extensions.AI.ChatMessage;

namespace SportRental.Admin.Services.Ai;

/// <summary>
/// AI-asystent dodawania produktu oparty na <c>Ziarno</c>: czyta zdjęcia i generuje propozycję
/// nazwy, opisu, kategorii i widełek cenowych. Zawsze działa w trybie propozycji (<c>Suggest</c>) —
/// właściciel zatwierdza i edytuje wartości w formularzu przed zapisem.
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
    string? PricingRationale);

public class ProductAiAssistant : IProductAiAssistant
{
    private const string SystemPrompt = """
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

        Zwróć WYŁĄCZNIE JSON, bez markdown, bez komentarzy:
        {
          "name": "string",
          "description": "string",
          "category": "string",
          "producer": "string lub null",
          "model": "string lub null",
          "dailyPriceLow": number,
          "dailyPriceHigh": number,
          "hourlyPriceLow": number lub null,
          "hourlyPriceHigh": number lub null,
          "pricingRationale": "string"
        }
        """;

    private readonly IZiarno _ziarno;
    private readonly ZiarnoAiAvailability _availability;
    private readonly ILogger<ProductAiAssistant> _logger;

    public ProductAiAssistant(
        IZiarno ziarno,
        ZiarnoAiAvailability availability,
        ILogger<ProductAiAssistant> logger)
    {
        _ziarno = ziarno;
        _availability = availability;
        _logger = logger;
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

    public static ProductSuggestion ParseSuggestion(string raw)
    {
        try
        {
            using var doc = JsonDocument.Parse(raw);
            var r = doc.RootElement;
            return new ProductSuggestion(
                Name: r.GetProperty("name").GetString() ?? "Sprzęt",
                Description: r.GetProperty("description").GetString() ?? string.Empty,
                Category: r.GetProperty("category").GetString() ?? "Inne",
                Producer: GetStringOrNull(r, "producer"),
                Model: GetStringOrNull(r, "model"),
                DailyPriceLow: GetDecimalOrNull(r, "dailyPriceLow"),
                DailyPriceHigh: GetDecimalOrNull(r, "dailyPriceHigh"),
                HourlyPriceLow: GetDecimalOrNull(r, "hourlyPriceLow"),
                HourlyPriceHigh: GetDecimalOrNull(r, "hourlyPriceHigh"),
                PricingRationale: GetStringOrNull(r, "pricingRationale"));
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException("AI zwróciło nieprawidłową odpowiedź. Spróbuj ponownie.", ex);
        }
    }

    public async Task<ProductSuggestion> GenerateFromImagesAsync(
        IReadOnlyList<(byte[] Data, string ContentType)> images,
        string? userHint = null,
        CancellationToken ct = default)
    {
        if (images.Count == 0)
            throw new ArgumentException("Co najmniej jedno zdjęcie wymagane.", nameof(images));

        if (!_availability.IsConfigured)
            throw new InvalidOperationException("Asystent AI nie jest skonfigurowany dla tego środowiska.");

        var messages = BuildMessages(images, userHint);
        var options = BuildChatOptions();
        var chat = _ziarno.Chat(SportRentalZiarnoConfiguration.ProductVisionTask);

        var sw = Stopwatch.StartNew();
        var response = await chat.GetResponseAsync(messages, options, ct);
        sw.Stop();

        var raw = response.Text ?? string.Empty;
        _logger.LogInformation(
            "ProductAi: {Images} zdjęć → {Bytes} bajtów odp. w {Ms}ms",
            Math.Min(images.Count, 6),
            raw.Length,
            sw.ElapsedMilliseconds);

        try
        {
            return ParseSuggestion(raw);
        }
        catch (InvalidOperationException ex)
        {
            _logger.LogError(ex, "ProductAi: nie udało się sparsować odpowiedzi JSON o długości {Length}", raw.Length);
            throw;
        }
    }

    private static string? GetStringOrNull(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var el)) return null;
        if (el.ValueKind == JsonValueKind.Null) return null;
        var s = el.GetString();
        return string.IsNullOrWhiteSpace(s) ? null : s;
    }

    private static decimal? GetDecimalOrNull(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var el)) return null;
        if (el.ValueKind == JsonValueKind.Null) return null;
        if (el.ValueKind == JsonValueKind.Number) return el.GetDecimal();
        if (el.ValueKind == JsonValueKind.String &&
            decimal.TryParse(el.GetString(), CultureInfo.InvariantCulture, out var d))
        {
            return d;
        }
        return null;
    }
}
