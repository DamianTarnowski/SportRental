using Microsoft.EntityFrameworkCore;
using SportRental.Infrastructure.Domain;

namespace SportRental.Infrastructure.Data;

/// <summary>
/// Jedna odpowiedź na pytania, czyj jest klient i kto może zmieniać jego dane. Te zapytania celowo widzą wszystkie sklepy,
/// więc nie wolno wstawiać ich do zapytania z filtrem sklepu: EF zdjąłby filtr z całości.
/// </summary>
public static class CustomerLinks
{
    /// <summary>
    /// Klienci, których pełny profil sklep może czytać: własni oraz ci, którzy coś w nim wypożyczyli. Sam zakup towaru
    /// daje tylko dane kontaktowe i do faktury, bo numer dokumentu i cudze notatki nie są do niego potrzebne.
    /// </summary>
    public static IQueryable<Customer> CustomersServedBy(this ApplicationDbContext db, Guid tenantId) =>
        db.Customers.IgnoreQueryFilters().Where(c => c.TenantId == tenantId ||
            db.Rentals.IgnoreQueryFilters().Any(r => r.CustomerId == c.Id && r.TenantId == tenantId));

    /// <summary>Klienci z własnym kontem oraz tacy, których używa też katalog albo inny sklep. Ich danych jeden sklep nie zmienia ani nie usuwa.</summary>
    public static IQueryable<Guid> SharedCustomers(this ApplicationDbContext db, Guid tenantId, IReadOnlyCollection<Guid> customerIds)
    {
        var ids = customerIds.ToArray();
        return db.Customers.IgnoreQueryFilters().Where(c => c.TenantId != tenantId && ids.Contains(c.Id)).Select(c => c.Id)
            .Union(db.MarketplaceOrders.IgnoreQueryFilters().Where(o => ids.Contains(o.CustomerId)).Select(o => o.CustomerId))
            .Union(db.Rentals.IgnoreQueryFilters().Where(r => r.TenantId != tenantId && ids.Contains(r.CustomerId)).Select(r => r.CustomerId))
            .Union(db.SaleOrders.IgnoreQueryFilters().Where(o => o.TenantId != tenantId && o.CustomerId != null && ids.Contains(o.CustomerId.Value)).Select(o => o.CustomerId!.Value));
    }

    public static Task<bool> IsSharedCustomerAsync(this ApplicationDbContext db, Guid tenantId, Guid customerId, CancellationToken ct = default) =>
        db.SharedCustomers(tenantId, [customerId]).AnyAsync(ct);
}
