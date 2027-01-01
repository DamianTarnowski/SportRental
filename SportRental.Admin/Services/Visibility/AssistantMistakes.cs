using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace SportRental.Admin.Services.Visibility;

/// <summary>
/// Nieznane narzędzie, brak pola albo zła data to pomyłka obcego programu, a nie awaria aplikacji. Dostaje odpowiedź, co poprawić,
/// a dziennik błędów zostaje czysty. Inaczej każdy mógłby zasypać go z internetu i zasłonić prawdziwe awarie.
/// </summary>
internal static class AssistantMistakes
{
    internal static McpRequestHandler<CallToolRequestParams, CallToolResult> Answer(McpRequestHandler<CallToolRequestParams, CallToolResult> next) =>
        async (request, ct) =>
        {
            if (MissingField(request) is { } field)
                return Refuse($"Brakuje pola „{field}”.");
            try
            {
                return await next(request, ct);
            }
            catch (McpException mistake)
            {
                return Refuse(mistake.Message);
            }
            catch (JsonException)
            {
                return Refuse("Jedno z pól ma zły typ. Sprawdź opis narzędzia.");
            }
        };

    private static string? MissingField(RequestContext<CallToolRequestParams> request)
    {
        if (request.MatchedPrimitive is not McpServerTool tool || !tool.ProtocolTool.InputSchema.TryGetProperty("required", out var required))
            return null;
        return required.EnumerateArray().Select(name => name.GetString()).FirstOrDefault(name => request.Params?.Arguments?.ContainsKey(name!) != true);
    }

    private static CallToolResult Refuse(string text) => new() { IsError = true, Content = [new TextContentBlock { Text = text }] };
}
