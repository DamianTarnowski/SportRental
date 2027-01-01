using Microsoft.EntityFrameworkCore;
using SportRental.Admin.Services.Ai;
using SportRental.Admin.Services.Logging;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;

namespace SportRental.Admin.Services.Visibility;

/// <summary>Jedna rzecz, której brak utrudnia znalezienie sklepu. <paramref name="Link"/> prowadzi tam, gdzie da się ją uzupełnić.</summary>
public sealed record VisibilityCheck(string Key, string Title, bool Done, string Reason, string Link, string Action);

public sealed record VisibilityReport(PublicShop Shop, bool IsDemo, IReadOnlyList<VisibilityCheck> Checks)
{
    public int Done => Checks.Count(check => check.Done);
}

/// <summary>Ustawienie właściciela: czy jego sklep mają pokazywać wyszukiwarki i asystenci AI.</summary>
public sealed class ShopVisibility(IDbContextFactory<ApplicationDbContext> factory, PublicShops shops, IAuditLogger audit)
{
    internal const int DescriptionLength = 80;

    public async Task<VisibilityReport?> ReadAsync(Guid tenantId, CancellationToken ct = default)
    {
        if (await shops.ReadNowAsync(tenantId, ct) is not { } shop)
            return null;
        await using var db = await factory.CreateTenantDbContextAsync(tenantId, ct);
        var demo = await db.Tenants.AsNoTracking().Where(t => t.Id == tenantId).Select(t => t.IsDemo).SingleAsync(ct);
        return new(shop, demo, Check(shop));
    }

    public async Task<bool> SetAsync(Guid tenantId, bool visible, AiActor actor, CancellationToken ct = default)
    {
        await using var db = await factory.CreateTenantDbContextAsync(tenantId, ct);
        var changed = await db.Tenants.Where(t => t.Id == tenantId && !t.IsDemo)
            .ExecuteUpdateAsync(set => set.SetProperty(t => t.SearchVisible, visible), ct);
        if (changed == 0)
            return false;
        await shops.ReadNowAsync(tenantId, ct);
        await audit.LogTenantActionAsync(tenantId, "SearchVisible", nameof(Tenant), tenantId,
            visible ? "Włączono pokazywanie sklepu w wyszukiwarkach i asystentach AI" : "Wyłączono pokazywanie sklepu w wyszukiwarkach i asystentach AI",
            actor.UserId, actor.Name, cancellationToken: ct);
        return true;
    }

    internal static IReadOnlyList<VisibilityCheck> Check(PublicShop shop)
    {
        const string company = "admin/company-settings";
        var withoutPhoto = shop.Gear.Count(item => item.ImageUrl is null);
        var withoutText = shop.Gear.Count(item => item.Description is not { Length: >= GearTexts.ShortText });
        return
        [
            new("address", "Adres i miasto", shop.HasPlace, "Bez nich nie trafisz do odpowiedzi na pytania o wypożyczalnię w okolicy.", company, "Dodaj adres"),
            new("map", "Punkt na mapie", shop.Lat is not null, "Klient widzi, jak daleko ma do Ciebie.", company, "Wskaż na mapie"),
            new("phone", "Telefon", shop.Phone is not null, "Wyszukiwarka pokaże przycisk połączenia.", company, "Dodaj telefon"),
            new("hours", "Godziny otwarcia", shop.Week is { Count: > 0 }, "Asystent odpowie, czy teraz jest otwarte.", "admin/business-hours", "Ustaw godziny"),
            new("description", "Opis wypożyczalni", shop.Description is { Length: >= DescriptionLength },
                "Napisz własnymi słowami, co wypożyczasz, dla kogo i co Cię wyróżnia. Wystarczą 3 zdania.", company, "Napisz opis"),
            new("gear", "Sprzęt w ofercie", shop.Gear.Count > 0, "Ceny i nazwy modeli to najczęstszy powód cytowania.", "admin/products", "Dodaj sprzęt"),
            new("photos", "Zdjęcia sprzętu", shop.Gear.Count > 0 && withoutPhoto == 0,
                shop.Gear.Count > 0 && withoutPhoto > 0 ? $"Bez zdjęcia: {withoutPhoto} z {shop.Gear.Count}." : "Zdjęcia trafiają też do wyszukiwarki grafiki.", "admin/products", "Dodaj zdjęcia"),
            new("texts", "Opisy sprzętu", shop.Gear.Count > 0 && withoutText == 0,
                shop.Gear.Count > 0 && withoutText > 0 ? $"Bez opisu: {withoutText} z {shop.Gear.Count}. Podaj rozmiary, rocznik i dla kogo jest ten sprzęt." : "Rozmiary i rocznik pomagają dobrać sprzęt.",
                "admin/products", "Uzupełnij opisy"),
            new("reviews", "Opinie klientów", shop.ReviewCount >= 3,
                shop.ReviewCount == 0 ? "Prośbę o opinię wysyłamy klientom po zwrocie sprzętu." : $"Masz opinie: {shop.ReviewCount}. Od trzech zaczynają coś mówić nowym klientom.", "admin/reviews", "Zobacz opinie")
        ];
    }
}
