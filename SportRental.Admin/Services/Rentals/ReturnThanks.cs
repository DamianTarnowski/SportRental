using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using SportRental.Admin.Services.Email;
using SportRental.Admin.Services.Sms;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;
using SportRental.Infrastructure.Tenancy;

namespace SportRental.Admin.Services.Rentals;

/// <summary>Podziękowanie po przyjęciu zwrotu: mail z prośbą o opinię i SMS, jeśli sklep go włączył.</summary>
public sealed class ReturnThanks(
    IDbContextFactory<ApplicationDbContext> factory, IEmailSender mail, ISmsSender sms, IReviewSurveyTokenService surveys,
    IDataProtectionProvider protection, IConfiguration configuration, ILogger<ReturnThanks> logger)
{
    /// <param name="adminUrl">Adres, pod którym działa panel; ankieta jest na tym samym serwerze.</param>
    public async Task SendAsync(Guid tenantId, Rental rental, string adminUrl, DateTime now)
    {
        if (rental.Customer is not { } customer)
            return;
        // Zwrot jest już zapisany. Kłopot z pocztą nie może zabrać klientowi SMS-a ani odwrotnie.
        await TryAsync(rental.Id, () => MailAsync(tenantId, rental, customer, adminUrl, now));
        await TryAsync(rental.Id, () => SmsAsync(tenantId, rental.Id, customer));
    }

    private async Task MailAsync(Guid tenantId, Rental rental, Customer customer, string adminUrl, DateTime now)
    {
        if (string.IsNullOrWhiteSpace(customer.Email) || customer.ReviewEmailsOptOut)
            return;
        var root = new Uri(adminUrl).GetLeftPart(UriPartial.Authority);
        var survey = $"{root}/ankieta/{rental.Id:D}?t={Uri.EscapeDataString(surveys.Generate(rental.Id))}";
        var optOut = protection.CreateProtector("ReviewOptOut").Protect(customer.Id.ToString("N"));
        await using var db = await factory.CreateTenantDbContextAsync(tenantId);
        var shop = (await MailShop.ReadAsync(db, tenantId, CancellationToken.None))?.Name;

        await mail.SendReturnThankYouAsync(customer.Email, customer.FullName, survey,
            $"{ClientAppUrlResolver.Resolve(configuration, root)}/reviews/opt-out?token={Uri.EscapeDataString(optOut)}", shop);

        await db.Rentals.Where(r => r.Id == rental.Id).ExecuteUpdateAsync(set => set
            .SetProperty(r => r.ReviewRequestCount, 1).SetProperty(r => r.LastReviewRequestSentAtUtc, now));
    }

    private async Task SmsAsync(Guid tenantId, Guid rentalId, Customer customer)
    {
        if (string.IsNullOrWhiteSpace(customer.PhoneNumber))
            return;
        await using var db = await factory.CreateTenantDbContextAsync(tenantId);
        if (await db.CompanyInfos.AsNoTracking().FirstOrDefaultAsync(c => c.TenantId == tenantId) is not { SmsThanksEnabled: true } company)
            return;
        // Okno zwrotu zna wynajem bez listy sprzętu, a sklep może ją mieć w treści.
        var rental = await db.Rentals.AsNoTracking().Include(r => r.Customer).Include(r => r.Items).SingleAsync(r => r.Id == rentalId);
        var ids = rental.Items.Select(item => item.ProductId).ToList();
        var names = await db.Products.AsNoTracking().Where(p => ids.Contains(p.Id)).ToDictionaryAsync(p => p.Id, p => p.Name);
        // Bez polskich znaków, bo z nimi SMS kosztuje więcej.
        var text = RentalReminderService.MessageOrNull(company.SmsThanksText) ?? "Dziekujemy za wypozyczenie! Do zobaczenia. {firma}";
        await sms.SendThanksMessageAsync(customer.PhoneNumber, customer.FullName,
            RentalReminderService.FillTemplate(text, rental, company, names));
    }

    private async Task TryAsync(Guid rentalId, Func<Task> send)
    {
        try
        {
            await send();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Zwrot wynajmu {RentalId} jest zapisany, ale podziękowanie nie wyszło", rentalId);
        }
    }
}
