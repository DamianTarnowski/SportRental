using Microsoft.EntityFrameworkCore;
using SportRental.Admin.Services.Time;
using SportRental.Infrastructure.Domain;

namespace SportRental.Admin.Services.Search;

/// <summary>Shared lookup for the rental directory, contract register and payment history.</summary>
internal static class RentalSearch
{
    internal static IQueryable<Rental> MatchText(IQueryable<Rental> query, string term)
    {
        term = term.Trim();
        if (term.Length == 0)
            return query;

        // The Contracts page prints UM/<Warsaw creation year>/<first six hex digits>.
        if (term.Split('/') is [var prefix, var yearText, var shortId]
            && prefix.Equals("UM", StringComparison.OrdinalIgnoreCase)
            && yearText.Length == 4 && int.TryParse(yearText, out var year) && year is > 1 and < 9999
            && shortId.Length is 6 or 8 && shortId.All(char.IsAsciiHexDigit))
        {
            var start = PolishTimeZone.ToUtc(new DateTime(year, 1, 1));
            var end = PolishTimeZone.ToUtc(new DateTime(year + 1, 1, 1));
            var key = shortId.ToLowerInvariant();
            return query.Where(r => r.CreatedAtUtc >= start && r.CreatedAtUtc < end && r.Id.ToString().StartsWith(key));
        }

        var reference = term.StartsWith('#') ? term[1..].Trim() : term;
        if (Guid.TryParse(reference, out var rentalId))
            return query.Where(r => r.Id == rentalId);

        var pattern = $"%{SearchService.EscapeLikePattern(term)}%";
        var idPattern = term.StartsWith('#') && reference.Length > 0
            ? $"%{SearchService.EscapeLikePattern(reference)}%" : pattern;

        return query.Where(r =>
            EF.Functions.ILike(r.Id.ToString(), idPattern, "\\")
            || (r.Notes != null && EF.Functions.ILike(r.Notes, pattern, "\\"))
            || (r.Customer != null && (EF.Functions.ILike(r.Customer.FullName, pattern, "\\")
                || (r.Customer.CompanyName != null && EF.Functions.ILike(r.Customer.CompanyName, pattern, "\\"))
                || (r.Customer.PhoneNumber != null && EF.Functions.ILike(r.Customer.PhoneNumber, pattern, "\\"))
                || (r.Customer.Email != null && EF.Functions.ILike(r.Customer.Email, pattern, "\\"))))
            || r.Items.Any(i => i.Product != null && (EF.Functions.ILike(i.Product.Name, pattern, "\\")
                || EF.Functions.ILike(i.Product.Sku, pattern, "\\"))));
    }
}
