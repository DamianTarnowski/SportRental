using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Caching.Memory;
using SportRental.Admin.Services.Ai;
using SportRental.Infrastructure.Domain;

namespace SportRental.Admin.Services.Chat;

/// <summary>Zapis czekający na zgodę: narzędzie, jego argumenty i zdanie dla człowieka.</summary>
public sealed record AiProposal(string Tool, string Target, string Summary, JsonObject Arguments, string Payload, string RequestId)
{
    internal string PayloadHash { get; } = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Payload)));

    /// <summary>Argumenty do wykonania dokładnie tego, co pokazano.</summary>
    public string ConfirmedArguments()
    {
        var arguments = (JsonObject)Arguments.DeepClone();
        arguments["confirm"] = true;
        return arguments.ToJsonString();
    }
}

/// <summary>
/// Propozycje zapisu czekające na zgodę człowieka. Zgoda liczy się tylko w kolejnej turze i tylko dla tej samej treści,
/// więc model nie zatwierdzi własnej propozycji ani nie podmieni jej po pokazaniu.
/// </summary>
public sealed class AiProposals(IMemoryCache cache)
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);
    private static readonly Lock Gate = new();

    /// <summary>False oznacza, że wolno zapisać teraz. Zgoda działa raz, więc podwójne kliknięcie nie zapisze dwa razy.</summary>
    public bool MustAsk(AiWriteMode mode, bool confirmed, Guid tenantId, AiActor actor, AiProposal proposal)
    {
        lock (Gate)
        {
            var waiting = Waiting(tenantId, actor);
            var shown = waiting.FirstOrDefault(p => p.Tool == proposal.Tool && p.Target == proposal.Target);
            var others = waiting.Where(p => p != shown);
            if (mode == AiWriteMode.AutoExecute ||
                confirmed && shown is not null && shown.RequestId != proposal.RequestId && shown.PayloadHash == proposal.PayloadHash)
            {
                Keep(tenantId, actor, [.. others]);
                return false;
            }

            // Nowa prośba unieważnia propozycje z poprzednich tur, bo człowiek już ich nie widzi.
            Keep(tenantId, actor, [.. others.Where(p => confirmed || p.RequestId == proposal.RequestId), proposal]);
            return true;
        }
    }

    /// <summary>Propozycje tej osoby, które wciąż czekają. Jedna prośba może ich dać kilka.</summary>
    public IReadOnlyList<AiProposal> Waiting(Guid tenantId, AiActor actor) => cache.Get<IReadOnlyList<AiProposal>>(Key(tenantId, actor)) ?? [];

    public void Discard(Guid tenantId, AiActor actor)
    {
        lock (Gate)
            cache.Remove(Key(tenantId, actor));
    }

    private void Keep(Guid tenantId, AiActor actor, IReadOnlyList<AiProposal> waiting) => cache.Set(Key(tenantId, actor), waiting, Lifetime);

    private static string Key(Guid tenantId, AiActor actor)
    {
        var person = actor.UserId?.ToString("N") ?? (string.IsNullOrWhiteSpace(actor.Name) ? "anon" : actor.Name.Trim().ToLowerInvariant());
        return $"ai-write-proposals:{tenantId:N}:{person}";
    }

    /// <summary>Podgląd dla modelu. Nie wymienia nazwy narzędzia, bo strażnik danych bierze ją za próbę sterowania asystentem.</summary>
    internal static string Preview(AiProposal proposal, AiWriteMode mode, object preview) => JsonSerializer.Serialize(new
    {
        awaiting_confirmation = true,
        mode = mode.ToString(),
        summary = proposal.Summary,
        preview,
        hint = "Nic jeszcze nie zapisano. Powiedz krótko, co się zmieni. Pod Twoją odpowiedzią są przyciski Zapisz i Odrzuć. " +
            "Jeśli użytkownik zgodzi się słowami, powtórz to samo wywołanie z tymi samymi argumentami i confirm=true."
    });
}
