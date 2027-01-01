using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using SportRental.Admin.Payments;
using SportRental.Admin.Services.Email;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;

namespace SportRental.Admin.Services.Dashboard;

/// <summary>Jedna rzecz do zrobienia przed startem. <paramref name="Link"/> prowadzi tam, gdzie da się ją zrobić.</summary>
public sealed record SetupStep(string Key, string Title, bool Done, string Reason, string Link, string Action);

/// <param name="TrialPayments">Stripe działa na kluczach testowych, więc klient jeszcze nie zapłaci naprawdę.</param>
public sealed record SetupList(IReadOnlyList<SetupStep> Steps, bool TrialPayments)
{
    public int Done => Steps.Count(step => step.Done);
}

/// <summary>„Pierwsze kroki” na pulpicie: czego brakuje, żeby klienci mogli rezerwować i kupować.</summary>
public sealed class ShopSetup(IDbContextFactory<ApplicationDbContext> factory, IOptions<StripeOptions> stripe)
{
    /// <summary>Null, gdy nie ma czego pokazywać: wszystko gotowe, lista schowana albo sklep demonstracyjny.</summary>
    public async Task<SetupList?> ReadAsync(Guid tenantId, CancellationToken ct = default)
    {
        await using var db = await factory.CreateTenantDbContextAsync(tenantId, ct);
        var shop = await db.Tenants.AsNoTracking().Where(t => t.Id == tenantId && !t.IsDemo && t.SetupHiddenAtUtc == null)
            .Select(t => new
            {
                t.SearchVisible,
                Company = db.CompanyInfos.FirstOrDefault(c => c.TenantId == t.Id),
                Gear = db.Products.Count(p => p.TenantId == t.Id && !p.IsDeleted && (p.DailyPrice > 0 || p.HourlyPrice > 0)),
                Goods = db.SaleProducts.Count(p => p.TenantId == t.Id && !p.IsDeleted),
                OnSale = db.SaleProducts.Count(p => p.TenantId == t.Id && !p.IsDeleted && p.IsActive && p.StockQuantity > 0)
            })
            .SingleOrDefaultAsync(ct);
        if (shop is null)
            return null;
        var hours = await db.BusinessHoursSchedules.AsNoTracking().Include(s => s.Days)
            .Where(s => s.TenantId == tenantId).FirstOrDefaultAsync(ct);
        var steps = Steps(shop.Company, hours, shop.Gear, shop.Goods, shop.OnSale, shop.SearchVisible);
        return steps.All(step => step.Done)
            ? null
            : new(steps, stripe.Value.SecretKey?.StartsWith("sk_test_", StringComparison.Ordinal) == true);
    }

    /// <summary>Chowa listę na stałe albo ją przywraca.</summary>
    public async Task HideAsync(Guid tenantId, bool hidden, CancellationToken ct = default)
    {
        await using var db = await factory.CreateTenantDbContextAsync(tenantId, ct);
        DateTime? at = hidden ? DateTime.UtcNow : null;
        await db.Tenants.Where(t => t.Id == tenantId).ExecuteUpdateAsync(set => set.SetProperty(t => t.SetupHiddenAtUtc, at), ct);
    }

    internal static IReadOnlyList<SetupStep> Steps(
        CompanyInfo? company, BusinessHoursSchedule? hours, int gear, int goods, int onSale, bool? searchVisible)
    {
        const string settings = "/admin/company-settings";
        List<SetupStep> steps =
        [
            new("company", "Dane firmy", Filled(company?.NIP) && Filled(company?.Address) && Filled(company?.City) && Filled(company?.PhoneNumber),
                "NIP, adres, miasto i telefon trafiają na umowy i faktury. Bez nich faktura nie powstanie.", settings, "Uzupełnij dane"),
            new("hours", "Godziny otwarcia", hours is { IsUnconfirmedDefault: false, Days.Count: > 0 },
                "Klient zarezerwuje odbiór tylko wtedy, gdy masz otwarte. Do czasu zapisu przyjmujemy 8–20 codziennie.", "/admin/business-hours", "Ustaw godziny"),
            new("gear", "Sprzęt do wypożyczenia", gear > 0,
                "Dodaj pierwszy sprzęt. Ze zdjęcia asystent podpowie nazwę, opis i kategorię.", "/admin/products", "Dodaj sprzęt")
        ];
        if (goods > 0)
            steps.Add(new("goods", "Towary na sprzedaż", onSale > 0,
                $"Żaden towar nie jest jeszcze w sprzedaży (masz ich {goods}). Sprawdź ceny, wpisz liczbę sztuk i przełącz na „Widoczny”.", "/admin/goods", "Przejdź do towarów"));
        if (new[] { company?.EmailReminderText, company?.EmailReminderText2, company?.EmailReminderText3 }
            .Any(text => Filled(text) && RentalReminderService.MessageOrNull(text) is null))
            steps.Add(new("reminders", "Treść przypomnień", false,
                "W szablonie e-maila jest sam adres zamiast wiadomości. Wpisz treść albo zostaw pole puste.", settings, "Popraw szablon"));
        // Świadome „nie” też jest decyzją, więc nie przypominamy o niej w kółko.
        steps.Add(new("visibility", "Google i ChatGPT", searchVisible is not null,
            "Zdecyduj, czy wyszukiwarki i asystenci AI mają pokazywać Twoją wypożyczalnię.", "/admin/visibility", "Ustaw widoczność"));
        return steps;
    }

    private static bool Filled(string? text) => !string.IsNullOrWhiteSpace(text);
}
