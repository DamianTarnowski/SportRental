using Microsoft.EntityFrameworkCore;
using SportRental.Admin.Services.Time;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;

namespace SportRental.Admin.Services.Search;

public sealed record ContractEntry(
    Guid RentalId, string CustomerName, string? CustomerEmail, DateTime CreatedAtUtc,
    DateTime StartDateUtc, DateTime EndDateUtc, decimal Amount, RentalStatus Status);

public sealed record ContractPage(Guid TenantId, string CompanyName, List<ContractEntry> Rows, int Number, int Total)
{
    internal const int Size = 24;
    internal int Pages => PagesFor(Total);
    internal static int PagesFor(int count) => Math.Max(1, (int)Math.Ceiling((double)count / Size));
}

internal static class ContractRegister
{
    internal static async Task<ContractPage> ReadAsync(
        ApplicationDbContext db, Guid tenantId, DateTime? from, DateTime? to, string? search, int page,
        string? knownCompany = null, CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfEqual(tenantId, Guid.Empty);
        var query = db.Rentals.AsNoTracking().Where(r =>
            r.TenantId == tenantId && r.ContractUrl != null && r.ContractUrl != "");
        if (from is { } first)
        {
            var startUtc = PolishTimeZone.ToUtc(first.Date);
            query = query.Where(r => r.CreatedAtUtc >= startUtc);
        }
        if (to is { } last && last.Date < DateTime.MaxValue.Date)
        {
            var endUtc = PolishTimeZone.ToUtc(last.Date.AddDays(1));
            query = query.Where(r => r.CreatedAtUtc < endUtc);
        }
        if (!string.IsNullOrWhiteSpace(search))
            query = RentalSearch.MatchText(query, search);

        var count = await query.CountAsync(ct);
        var number = Math.Clamp(page, 1, ContractPage.PagesFor(count));
        var entries = await query.OrderByDescending(r => r.CreatedAtUtc).ThenBy(r => r.Id)
            .Skip((number - 1) * ContractPage.Size).Take(ContractPage.Size)
            .Select(r => new ContractEntry(r.Id, r.Customer != null ? r.Customer.FullName : "—",
                r.Customer != null ? r.Customer.Email : null,
                r.CreatedAtUtc, r.StartDateUtc, r.EndDateUtc, r.TotalAmount, r.Status))
            .ToListAsync(ct);
        var company = knownCompany ?? await db.CompanyInfos.AsNoTracking()
            .Where(c => c.TenantId == tenantId).Select(c => c.Name).FirstOrDefaultAsync(ct) ?? "RentSpot";

        return new ContractPage(tenantId, company, entries, number, count);
    }
}
