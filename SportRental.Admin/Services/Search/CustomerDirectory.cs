using System.Text;
using Microsoft.EntityFrameworkCore;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;
using SportRental.Shared.Time;

namespace SportRental.Admin.Services.Search;

internal sealed record CustomerPage(List<Customer> Rows, HashSet<Guid> Shared, int Number, int Total)
{
    internal const int Size = 24;
    internal int Pages => PageCount(Total);
    internal static int PageCount(int count) => Math.Max(1, (int)Math.Ceiling((double)count / Size));
}

/// <summary>One customer selection for the staff view and its complete CSV export.</summary>
internal sealed record CustomerDirectory(string? Search, Guid? Highlight)
{
    private IOrderedQueryable<Customer> Query(ApplicationDbContext db, Guid tenantId)
    {
        var query = db.RequireTenant(tenantId).Customers.AsNoTracking();
        if (Highlight is { } id)
            query = query.Where(c => c.Id == id);

        return Match(db, query, Search).OrderByDescending(c => c.CreatedAtUtc).ThenBy(c => c.Id);
    }

    internal static IQueryable<Customer> Match(ApplicationDbContext db, IQueryable<Customer> query, string? search)
    {
        if (!string.IsNullOrWhiteSpace(search))
        {
            var text = search.Trim();
            var shop = db.TenantId;
            var pattern = PolishSearch.Pattern(text);
            var digits = text.All(c => char.IsAsciiDigit(c) || c is '+' or '(' or ')' or '-' or ' ')
                ? string.Concat(text.Where(char.IsAsciiDigit)) : "";
            query = query.Where(c => EF.Functions.Like(PolishSearch.Plain(c.FullName), pattern, "\\")
                || (c.Email != null && EF.Functions.Like(PolishSearch.Plain(c.Email), pattern, "\\"))
                || (c.CompanyName != null && EF.Functions.Like(PolishSearch.Plain(c.CompanyName), pattern, "\\"))
                || (c.Tags != null && (c.TenantId == shop || db.Rentals.Any(r => r.CustomerId == c.Id && r.TenantId == shop)) && EF.Functions.Like(PolishSearch.Plain(c.Tags), pattern, "\\"))
                || (c.PhoneNumber != null && (EF.Functions.Like(PolishSearch.Plain(c.PhoneNumber), pattern, "\\")
                    || (digits != "" && c.PhoneNumber.Replace(" ", "").Replace("-", "")
                        .Replace("(", "").Replace(")", "").Contains(digits))))
                || (c.Nip != null && (EF.Functions.Like(PolishSearch.Plain(c.Nip), pattern, "\\")
                    || (digits != "" && c.Nip.Replace("-", "").Replace(" ", "").Contains(digits)))));
        }

        return query;
    }

    internal async Task<CustomerPage> ReadAsync(
        ApplicationDbContext db, Guid tenantId, int page, CancellationToken ct = default)
    {
        var query = Query(db, tenantId);
        var count = await query.CountAsync(ct);
        var number = Math.Clamp(page, 1, CustomerPage.PageCount(count));
        var customers = await query.Skip((number - 1) * CustomerPage.Size)
            .Take(CustomerPage.Size).ToListAsync(ct);
        if (customers.Count == 0)
            return new CustomerPage([], [], 1, 0);

        // These are only eligibility checks for the already visible IDs. Never
        // widen the tenant-scoped customer query with an unfiltered join.
        var ids = customers.Select(c => c.Id).ToArray();
        var shared = await db.SharedCustomers(tenantId, ids).ToHashSetAsync(ct);
        var served = await db.CustomersServedBy(tenantId).Where(c => ids.Contains(c.Id)).Select(c => c.Id).ToHashSetAsync(ct);
        foreach (var buyer in customers.Where(c => !served.Contains(c.Id)))
            (buyer.DocumentNumber, buyer.Address, buyer.Notes, buyer.Tags) = (null, null, null, null);
        return new CustomerPage(customers, shared, number, count);
    }

    internal async Task<int> WriteCsvAsync(
        ApplicationDbContext db, Guid tenantId, Stream destination, CancellationToken ct = default)
    {
        // Bez CustomersServedBy: jego IgnoreQueryFilters zdjęłoby filtr sklepu z całego zapytania. Wynajmy są tu już tylko z tego sklepu.
        var contacts = Query(db, tenantId).Select(c => new { Customer = c, Served = c.TenantId == tenantId || db.Rentals.Any(r => r.CustomerId == c.Id && r.TenantId == tenantId) }).Select(row => new
        {
            row.Customer.FullName, row.Customer.Email, row.Customer.PhoneNumber, Address = row.Served ? row.Customer.Address : null,
            Tags = row.Served ? row.Customer.Tags : null, row.Customer.CreatedAtUtc, row.Customer.CompanyName, row.Customer.Nip
        });
        await using var writer = new StreamWriter(destination, new UTF8Encoding(true), 16384, leaveOpen: true)
        {
            NewLine = "\r\n"
        };
        await writer.WriteLineAsync("Imię i nazwisko;E-mail;Telefon;Adres;Tagi;Data utworzenia;Firma;NIP");

        int count = 0;
        await foreach (var c in contacts.AsAsyncEnumerable().WithCancellation(ct))
        {
            var line = string.Join(';', Field(c.FullName), Field(c.Email), Field(c.PhoneNumber), Field(c.Address),
                Field(c.Tags), c.CreatedAtUtc.ToPolishTime().ToString("dd.MM.yyyy HH:mm"), Field(c.CompanyName), Field(c.Nip));
            await writer.WriteLineAsync(line.AsMemory(), ct);
            count++;
        }
        return count;
    }

    private static string Field(string? value)
    {
        if (string.IsNullOrEmpty(value))
            return string.Empty;
        if (value[0] is '=' or '+' or '-' or '@' or '\t' or '\r' or '\n')
            value = "'" + value;
        if (value.AsSpan().IndexOfAny(";\"\r\n") < 0)
            return value;
        return "\"" + value.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
    }
}
