using System.Text.Encodings.Web;
using System.Text.Json;
using SportRental.Admin.Services.Visibility;

namespace SportRental.Admin.Services.Chat;

/// <summary>Odpowiada asystentowi w panelu, czy i jak klienci znajdują ten sklep. Niczego nie włącza.</summary>
public sealed class VisibilityTools(ShopVisibility visibility, SearchVisits visits, IConfiguration configuration, IHostEnvironment environment)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public async Task<string> ReadAsync(Guid tenantId, CancellationToken ct)
    {
        if (await visibility.ReadAsync(tenantId, ct) is not { } report)
            return JsonSerializer.Serialize(new { error = "Nie ma jeszcze danych tej wypożyczalni." }, Json);
        var site = ClientAppUrlResolver.TryResolveSecurityBaseUrl(configuration, environment, out var trusted) ? trusted.TrimEnd('/') : "";
        return JsonSerializer.Serialize(new
        {
            shopPage = $"{site}/{report.Shop.Path}",
            status = report switch
            {
                { IsDemo: true } => "Sklep pokazowy nigdy nie trafia do wyszukiwarek.",
                { Shop.SearchVisible: true } => "Widoczność jest włączona. Wyszukiwarki i asystenci AI mogą pokazywać sklep, sprzęt i towary.",
                { Shop.SearchVisible: false } => "Właściciel wyłączył widoczność.",
                _ => "Właściciel nie włączył jeszcze widoczności. To pierwszy krok: przełącznik na stronie Widoczność."
            },
            missing = report.Checks.Where(check => !check.Done).Select(check => new { check.Title, check.Reason, page = "/" + check.Link }),
            ready = report.Checks.Where(check => check.Done).Select(check => check.Title),
            visitsLast30Days = (await visits.ReadAsync(tenantId, 30, ct)).Select(visit => new { from = visit.Source.Name, visit.Count }),
            inThisPanel = new[]
            {
                "Widoczność (/admin/visibility): przełącznik, podgląd wyniku w Google i lista braków.",
                "Widoczność, przycisk „Napisz teksty reklam”: gotowe reklamy do ChatGPT i Google Ads z prawdziwych cen sklepu.",
                "Widoczność, przycisk „Napisz z AI”: brakujące opisy sprzętu. Każdy opis właściciel może poprawić w Produktach (/admin/products)."
            },
            outsideThisPanel = new[]
            {
                "Wizytówka Google (business.google.com) z linkiem do shopPage, tym samym adresem, telefonem i godzinami.",
                "Prośby o opinie w Google od prawdziwych klientów.",
                "Reklama w ChatGPT (Polska jest na liście krajów, najniższy budżet 65 zł dziennie, stan na styczeń 2027) i Google Ads (bez najniższego budżetu). Konto i koszt są po stronie właściciela. Najpierw wizytówka, zdjęcia i opisy, bo są bezpłatne."
            },
            handledByRentSpot = "Mapa strony, dane schema.org, robots.txt z dostępem dla OAI-SearchBot i serwer MCP dla asystentów. Właściciel nie musi tego ustawiać ani zakładać podstron."
        }, Json);
    }
}
