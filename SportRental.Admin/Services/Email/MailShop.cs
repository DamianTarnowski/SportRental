using Microsoft.EntityFrameworkCore;
using SportRental.Admin.Services.Sales;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;
using SportRental.Shared.Identity;

namespace SportRental.Admin.Services.Email;

/// <summary>Wypożyczalnia widziana z maila: jak się podpisać i dokąd pisać do właściciela.</summary>
internal sealed record MailShop(string Name, bool IsDemo, string? Address, string? Phone, string? Email, string? Inbox)
{
    internal static async Task<MailShop?> ReadAsync(ApplicationDbContext db, Guid tenantId, CancellationToken ct)
    {
        var row = await db.Tenants.AsNoTracking().Where(t => t.Id == tenantId)
            .Select(t => new
            {
                t.Name,
                t.IsDemo,
                Company = db.CompanyInfos.FirstOrDefault(c => c.TenantId == t.Id),
                // Sklep bez adresu w „Ustawieniach firmy” też ma dostać wiadomość, więc zostaje konto właściciela.
                Owner = db.TenantUsers.Where(u => u.TenantId == t.Id && u.Role == RoleNames.Owner)
                    .Join(db.Users, u => u.UserId, account => account.Id, (_, account) => account.Email)
                    .Where(email => email != null && email != "").OrderBy(email => email).FirstOrDefault()
            })
            .SingleOrDefaultAsync(ct);
        if (row is null)
            return null;
        return new(SaleCatalog.ShopName(row.Company?.Name, row.Name), row.IsDemo, Place(row.Company),
            row.Company?.PhoneNumber, row.Company?.Email,
            // „Ustawienia firmy” pokazują tylko zwykły adres, więc ma pierwszeństwo. Błędny pomijamy, żeby wiadomość nie przepadła.
            new[] { row.Company?.Email, row.Company?.AdminEmail, row.Owner }.Select(MailFrame.ReplyTo).FirstOrDefault(address => address is not null));
    }

    internal static string? Place(CompanyInfo? company) =>
        string.Join(", ", new[] { company?.Address, $"{company?.PostalCode} {company?.City}".Trim() }.Where(part => !string.IsNullOrWhiteSpace(part)))
            is { Length: > 0 } place ? place : null;
}
