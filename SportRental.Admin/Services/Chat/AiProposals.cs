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

    /// <summary>False oznacza, że wolno zapisać teraz.</summary>
    public bool MustAsk(AiWriteMode mode, bool confirmed, Guid tenantId, AiActor actor, AiProposal proposal)
    {
        var key = Key(tenantId, actor, $"{proposal.Tool}:{proposal.Target}");
        var allowed = mode == AiWriteMode.AutoExecute ||
            confirmed && cache.TryGetValue(key, out AiProposal? shown) && shown is not null &&
            shown.RequestId != proposal.RequestId && shown.PayloadHash == proposal.PayloadHash;
        if (allowed)
        {
            cache.Remove(key);
            cache.Remove(Key(tenantId, actor, "latest"));
            return false;
        }

        cache.Set(key, proposal, Lifetime);
        cache.Set(Key(tenantId, actor, "latest"), proposal, Lifetime);
        return true;
    }

    /// <summary>Ostatnia propozycja tej osoby, która wciąż czeka.</summary>
    public AiProposal? Latest(Guid tenantId, AiActor actor) => cache.Get<AiProposal>(Key(tenantId, actor, "latest"));

    public void Discard(Guid tenantId, AiActor actor)
    {
        if (Latest(tenantId, actor) is { } proposal)
            cache.Remove(Key(tenantId, actor, $"{proposal.Tool}:{proposal.Target}"));
        cache.Remove(Key(tenantId, actor, "latest"));
    }

    private static string Key(Guid tenantId, AiActor actor, string what)
    {
        var person = actor.UserId?.ToString("N") ?? (string.IsNullOrWhiteSpace(actor.Name) ? "anon" : actor.Name.Trim().ToLowerInvariant());
        return $"ai-write-proposal:{tenantId:N}:{person}:{what}";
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
