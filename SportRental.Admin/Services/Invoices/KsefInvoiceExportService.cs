using System.Globalization;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Microsoft.EntityFrameworkCore;
using SportRental.Admin.Services.Time;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;
using SportRental.Infrastructure.Tenancy;
using Ziarno.Polish;

namespace SportRental.Admin.Services.Invoices;

public interface IKsefInvoiceExportService
{
    Task<(byte[] XmlBytes, string FileName, string InvoiceNumber)> GenerateKsefFa3XmlAsync(
        Guid invoiceId,
        Guid tenantId,
        CancellationToken ct = default);

    Task<(byte[] CsvBytes, string FileName, int RowCount)> ExportInvoicesCsvAsync(
        Guid tenantId,
        DateOnly? fromDate = null,
        DateOnly? toDate = null,
        CancellationToken ct = default);
}

/// <summary>
/// Eksport faktur VAT do ustrukturyzowanego formatu KSeF FA(3) (<c>kodSystemowy="FA (3)"</c>, <c>wersjaSchemy="1-0E"</c>,
/// przestrzeń nazw <c>http://crd.gov.pl/wzor/2025/06/25/13775/</c>) oraz okresowego rejestru sprzedaży CSV (UTF-8 z BOM)
/// dla biur rachunkowych.
/// </summary>
public sealed class KsefInvoiceExportService(IDbContextFactory<ApplicationDbContext> dbFactory) : IKsefInvoiceExportService
{
    public const string KsefFa3Namespace = "http://crd.gov.pl/wzor/2025/06/25/13775/";

    public async Task<(byte[] XmlBytes, string FileName, string InvoiceNumber)> GenerateKsefFa3XmlAsync(
        Guid invoiceId,
        Guid tenantId,
        CancellationToken ct = default)
    {
        if (tenantId == Guid.Empty)
        {
            throw new UnauthorizedAccessException("Wymagany kontekst wypożyczalni (TenantId).");
        }

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        db.RequireTenant(tenantId);

        var invoice = await db.Invoices
            .AsNoTracking()
            .Include(i => i.Customer)
            .Include(i => i.Rental)
                .ThenInclude(r => r!.Items)
                    .ThenInclude(ri => ri.Product)
            .FirstOrDefaultAsync(i => i.Id == invoiceId, ct)
            ?? throw new KeyNotFoundException("Nie znaleziono faktury VAT.");

        if (invoice.Status == InvoiceStatus.Cancelled)
        {
            throw new InvalidOperationException("Nie można wyeksportować anulowanej faktury do KSeF.");
        }

        var tenant = await db.Tenants
            .AsNoTracking()
            .FirstOrDefaultAsync(t => t.Id == tenantId, ct)
            ?? throw new InvalidOperationException("Nie znaleziono danych wypożyczalni.");

        var company = await db.CompanyInfos
            .AsNoTracking()
            .FirstOrDefaultAsync(c => c.TenantId == tenantId, ct);

        var frozenSellerNip = NormalizeDigits(invoice.SellerNip);
        var sellerNip = SportRental.Shared.Validation.PolishNipValidator.IsValid(frozenSellerNip)
            ? frozenSellerNip
            : NormalizeDigits(company?.NIP);
        if (!SportRental.Shared.Validation.PolishNipValidator.IsValid(sellerNip))
        {
            throw new InvalidOperationException(
                "Przed eksportem do KSeF FA(3) uzupełnij poprawny 10-cyfrowy NIP sprzedawcy w Ustawieniach firmy.");
        }

        var hasFrozenSeller = !string.IsNullOrWhiteSpace(invoice.SellerName) || !string.IsNullOrWhiteSpace(invoice.SellerNip);
        var rawSellerName = hasFrozenSeller && !string.IsNullOrWhiteSpace(invoice.SellerName)
            ? invoice.SellerName
            : (!string.IsNullOrWhiteSpace(company?.Name) ? company.Name : tenant.Name);
        var rawSellerAddr1 = hasFrozenSeller && !string.IsNullOrWhiteSpace(invoice.SellerAddress)
            ? invoice.SellerAddress
            : (!string.IsNullOrWhiteSpace(company?.Address) ? company.Address : "Brak ulicy");
        var rawSellerPostal = hasFrozenSeller && (!string.IsNullOrWhiteSpace(invoice.SellerPostalCode) || !string.IsNullOrWhiteSpace(invoice.SellerCity))
            ? invoice.SellerPostalCode
            : company?.PostalCode;
        var rawSellerCity = hasFrozenSeller && (!string.IsNullOrWhiteSpace(invoice.SellerPostalCode) || !string.IsNullOrWhiteSpace(invoice.SellerCity))
            ? invoice.SellerCity
            : company?.City;

        var sellerName = SanitizeXmlText(rawSellerName);
        var sellerAddr1 = SanitizeXmlText(rawSellerAddr1);
        var sellerAddr2 = SanitizeXmlText(BuildCityLine(rawSellerPostal, rawSellerCity));

        var hasFrozenBuyer = invoice.BuyerFullName is not null;
        var rawBuyerFullName = hasFrozenBuyer ? invoice.BuyerFullName : invoice.Customer?.FullName;
        var rawBuyerCompanyName = hasFrozenBuyer ? invoice.BuyerCompanyName : invoice.Customer?.CompanyName;
        var rawBuyerNip = hasFrozenBuyer ? invoice.BuyerNip : invoice.Customer?.Nip;
        var rawBuyerAddress = hasFrozenBuyer ? invoice.BuyerAddress : invoice.Customer?.Address;

        var buyerNip = NormalizeDigits(rawBuyerNip);
        if (!string.IsNullOrWhiteSpace(rawBuyerNip) && !SportRental.Shared.Validation.PolishNipValidator.IsValid(buyerNip))
        {
            throw new InvalidOperationException(
                "NIP nabywcy na fakturze ma nieprawidłowy format lub sumę kontrolną. Popraw NIP klienta przed eksportem do KSeF FA(3).");
        }

        var buyerDisplayName = !string.IsNullOrWhiteSpace(rawBuyerCompanyName)
            ? rawBuyerCompanyName
            : (!string.IsNullOrWhiteSpace(rawBuyerFullName) ? rawBuyerFullName : "Nabywca detaliczny");
        var buyerName = SanitizeXmlText(buyerDisplayName);
        var buyerAddress = SanitizeXmlText(rawBuyerAddress);

        var issuedLocal = PolishTimeZone.FromUtc(invoice.IssuedAtUtc);
        var dueLocal = PolishTimeZone.FromUtc(invoice.DueAtUtc);
        var serviceEndLocal = invoice.Rental is not null
            ? PolishTimeZone.FromUtc(invoice.Rental.EndDateUtc)
            : issuedLocal;

        var vatCode = NormalizeVatRateCode(invoice.VatRate, out var vatDecimalRate);

        XNamespace ns = KsefFa3Namespace;

        var podmiot2Ident = !string.IsNullOrEmpty(buyerNip)
            ? new XElement(ns + "DaneIdentyfikacyjne",
                new XElement(ns + "NIP", buyerNip),
                new XElement(ns + "Nazwa", buyerName))
            : new XElement(ns + "DaneIdentyfikacyjne",
                new XElement(ns + "BrakID", "1"),
                new XElement(ns + "Nazwa", buyerName));

        var podmiot2 = new XElement(ns + "Podmiot2", podmiot2Ident);
        if (!string.IsNullOrWhiteSpace(buyerAddress))
        {
            podmiot2.Add(new XElement(ns + "Adres",
                new XElement(ns + "KodKraju", "PL"),
                new XElement(ns + "AdresL1", buyerAddress)));
        }
        podmiot2.Add(new XElement(ns + "JST", "2"));
        podmiot2.Add(new XElement(ns + "GV", "2"));

        var faElement = new XElement(ns + "Fa",
            new XElement(ns + "KodWaluty", "PLN"),
            new XElement(ns + "P_1", issuedLocal.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
            new XElement(ns + "P_2", SanitizeXmlText(invoice.Number)),
            new XElement(ns + "P_6", serviceEndLocal.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)));

        if (vatCode == "8")
        {
            faElement.Add(
                new XElement(ns + "P_13_2", FmtMoney(invoice.NetAmount)),
                new XElement(ns + "P_14_2", FmtMoney(invoice.VatAmount)));
        }
        else if (vatCode == "zw")
        {
            faElement.Add(new XElement(ns + "P_13_7", FmtMoney(invoice.NetAmount)));
        }
        else
        {
            faElement.Add(
                new XElement(ns + "P_13_1", FmtMoney(invoice.NetAmount)),
                new XElement(ns + "P_14_1", FmtMoney(invoice.VatAmount)));
        }

        faElement.Add(
            new XElement(ns + "P_15", FmtMoney(invoice.GrossAmount)),
            new XElement(ns + "Adnotacje",
                new XElement(ns + "P_16", "2"),
                new XElement(ns + "P_17", "2"),
                new XElement(ns + "P_18", "2"),
                new XElement(ns + "P_18A", "2"),
                new XElement(ns + "Zwolnienie",
                    vatCode == "zw"
                        ? new object[]
                        {
                            new XElement(ns + "P_19", "1"),
                            new XElement(ns + "P_19A", "Zwolnienie ze względu na nieprzekroczenie limitu wartości sprzedaży (art. 113 ust. 1 i 9 ustawy o VAT)")
                        }
                        : new XElement(ns + "P_19N", "1")),
                new XElement(ns + "NoweSrodkiTransportu",
                    new XElement(ns + "P_22N", "1")),
                new XElement(ns + "P_23", "2"),
                new XElement(ns + "PMarzy",
                    new XElement(ns + "P_PMarzyN", "1"))),
            new XElement(ns + "RodzajFaktury", "VAT"));

        foreach (var line in BuildLineElements(ns, invoice, vatCode, vatDecimalRate))
        {
            faElement.Add(line);
        }

        var platnosc = new XElement(ns + "Platnosc");
        if (invoice.Status == InvoiceStatus.Paid)
        {
            var paidDate = invoice.Rental?.PaidAtUtc is { } paidUtc
                ? PolishTimeZone.FromUtc(paidUtc)
                : issuedLocal;
            platnosc.Add(
                new XElement(ns + "Zaplacono", "1"),
                new XElement(ns + "DataZaplaty", paidDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)));
        }
        else
        {
            platnosc.Add(
                new XElement(ns + "TerminPlatnosci",
                    new XElement(ns + "Termin", dueLocal.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))));
        }
        faElement.Add(platnosc);

        var doc = new XDocument(
            new XDeclaration("1.0", "utf-8", null),
            new XElement(ns + "Faktura",
                new XElement(ns + "Naglowek",
                    new XElement(ns + "KodFormularza",
                        new XAttribute("kodSystemowy", "FA (3)"),
                        new XAttribute("wersjaSchemy", "1-0E"),
                        "FA"),
                    new XElement(ns + "WariantFormularza", "3"),
                    new XElement(ns + "DataWytworzeniaFa", invoice.IssuedAtUtc.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture)),
                    new XElement(ns + "SystemInfo", "RentSpot SaaS")),
                new XElement(ns + "Podmiot1",
                    new XElement(ns + "DaneIdentyfikacyjne",
                        new XElement(ns + "NIP", sellerNip),
                        new XElement(ns + "Nazwa", sellerName)),
                    new XElement(ns + "Adres",
                        new XElement(ns + "KodKraju", "PL"),
                        new XElement(ns + "AdresL1", sellerAddr1),
                        new XElement(ns + "AdresL2", sellerAddr2))),
                podmiot2,
                faElement));

        using var ms = new MemoryStream();
        var writerSettings = new XmlWriterSettings
        {
            Encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            Indent = true,
            OmitXmlDeclaration = false
        };
        using (var xmlWriter = XmlWriter.Create(ms, writerSettings))
        {
            doc.Save(xmlWriter);
        }

        var safeNumber = invoice.Number.Replace('/', '_').Replace('\\', '_');
        return (ms.ToArray(), $"KSeF_FA3_{safeNumber}.xml", invoice.Number);
    }

    public async Task<(byte[] CsvBytes, string FileName, int RowCount)> ExportInvoicesCsvAsync(
        Guid tenantId,
        DateOnly? fromDate = null,
        DateOnly? toDate = null,
        CancellationToken ct = default)
    {
        if (tenantId == Guid.Empty)
        {
            throw new UnauthorizedAccessException("Wymagany kontekst wypożyczalni (TenantId).");
        }

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        db.RequireTenant(tenantId);

        var query = db.Invoices
            .AsNoTracking()
            .Include(i => i.Customer)
            .Include(i => i.Rental)
            .Where(i => i.Status != InvoiceStatus.Cancelled);

        if (fromDate.HasValue)
        {
            var startUtc = PolishTimeZone.ToUtc(fromDate.Value.ToDateTime(TimeOnly.MinValue));
            query = query.Where(i => i.IssuedAtUtc >= startUtc);
        }

        if (toDate.HasValue)
        {
            var endExclusiveUtc = PolishTimeZone.ToUtc(toDate.Value.AddDays(1).ToDateTime(TimeOnly.MinValue));
            query = query.Where(i => i.IssuedAtUtc < endExclusiveUtc);
        }

        var invoices = await query
            .OrderBy(i => i.IssuedAtUtc)
            .ThenBy(i => i.Number)
            .ToListAsync(ct);

        var sb = new StringBuilder();
        sb.AppendLine("NumerFaktury;DataWystawienia;TerminPlatnosci;Status;Nabywca;EmailNabywcy;StawkaVAT;KwotaNettoPLN;KwotaVATPLN;KwotaBruttoPLN;MetodaPlatnosci;IdWynajmu;NipNabywcy;NazwaFirmyNabywcy");

        foreach (var inv in invoices)
        {
            var issuedLocal = PolishTimeZone.FromUtc(inv.IssuedAtUtc).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var dueLocal = PolishTimeZone.FromUtc(inv.DueAtUtc).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var statusLabel = inv.Status switch
            {
                InvoiceStatus.Paid => "Oplacona",
                InvoiceStatus.Issued => "Wystawiona",
                InvoiceStatus.Draft => "Szkic",
                _ => inv.Status.ToString()
            };
            var hasFrozenBuyer = inv.BuyerFullName is not null;
            var frozenCompany = hasFrozenBuyer ? inv.BuyerCompanyName : inv.Customer?.CompanyName;
            var frozenFullName = hasFrozenBuyer ? inv.BuyerFullName : inv.Customer?.FullName;
            var frozenEmail = hasFrozenBuyer ? inv.BuyerEmail : inv.Customer?.Email;
            var frozenNip = hasFrozenBuyer ? inv.BuyerNip : inv.Customer?.Nip;
            var buyerLabel = !string.IsNullOrWhiteSpace(frozenCompany)
                ? frozenCompany
                : (!string.IsNullOrWhiteSpace(frozenFullName) ? frozenFullName : "Nabywca detaliczny");

            sb.Append(EscapeCsvCell(inv.Number)).Append(';')
              .Append(EscapeCsvCell(issuedLocal)).Append(';')
              .Append(EscapeCsvCell(dueLocal)).Append(';')
              .Append(EscapeCsvCell(statusLabel)).Append(';')
              .Append(EscapeCsvCell(buyerLabel)).Append(';')
              .Append(EscapeCsvCell(frozenEmail ?? string.Empty)).Append(';')
              .Append(EscapeCsvCell(inv.VatRate)).Append(';')
              .Append(FmtMoney(inv.NetAmount)).Append(';')
              .Append(FmtMoney(inv.VatAmount)).Append(';')
              .Append(FmtMoney(inv.GrossAmount)).Append(';')
              .Append(EscapeCsvCell(inv.Rental?.PaymentMethod ?? string.Empty)).Append(';')
              .Append(inv.RentalId.ToString("D")).Append(';')
              .Append(EscapeCsvCell(NormalizeDigits(frozenNip))).Append(';')
              .Append(EscapeCsvCell(frozenCompany ?? string.Empty))
              .AppendLine();
        }

        byte[] csvBytes = [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes(sb.ToString())];
        var periodSuffix = (fromDate, toDate) switch
        {
            ({ } f, { } t) => $"{f:yyyyMMdd}_{t:yyyyMMdd}",
            ({ } f, null) => $"od_{f:yyyyMMdd}",
            (null, { } t) => $"do_{t:yyyyMMdd}",
            _ => PolishTimeZone.Today.ToString("yyyyMM", CultureInfo.InvariantCulture)
        };

        return (csvBytes, $"rejestr_faktur_vat_{periodSuffix}.csv", invoices.Count);
    }

    private static List<XElement> BuildLineElements(
        XNamespace ns,
        Invoice invoice,
        string vatCode,
        decimal vatDecimalRate)
    {
        var items = invoice.Rental?.Items?.ToList() ?? [];
        if (items.Count == 0 || items.Sum(i => i.Subtotal) <= 0m)
        {
            return
            [
                new XElement(ns + "FaWiersz",
                    new XElement(ns + "NrWierszaFa", "1"),
                    new XElement(ns + "P_7", "Usługa wypożyczenia sprzętu sportowego"),
                    new XElement(ns + "P_8A", "usł."),
                    new XElement(ns + "P_8B", "1"),
                    new XElement(ns + "P_9B", FmtMoney(invoice.GrossAmount)),
                    new XElement(ns + "P_11", FmtMoney(invoice.NetAmount)),
                    new XElement(ns + "P_11Vat", FmtMoney(invoice.VatAmount)),
                    new XElement(ns + "P_12", vatCode))
            ];
        }

        var rawGrossSum = items.Sum(i => i.Subtotal);
        var lines = new List<XElement>(items.Count);
        decimal allocatedGross = 0m;
        decimal allocatedNet = 0m;
        decimal allocatedVat = 0m;

        for (var idx = 0; idx < items.Count; idx++)
        {
            var item = items[idx];
            var isLast = idx == items.Count - 1;
            var qty = Math.Max(1, item.Quantity);

            decimal lineGross;
            decimal lineNet;
            decimal lineVat;

            if (isLast)
            {
                lineGross = Math.Round(invoice.GrossAmount - allocatedGross, 2, MidpointRounding.AwayFromZero);
                lineNet = Math.Round(invoice.NetAmount - allocatedNet, 2, MidpointRounding.AwayFromZero);
                lineVat = Math.Round(invoice.VatAmount - allocatedVat, 2, MidpointRounding.AwayFromZero);
            }
            else
            {
                var ratio = item.Subtotal / rawGrossSum;
                lineGross = Math.Round(invoice.GrossAmount * ratio, 2, MidpointRounding.AwayFromZero);
                lineNet = Math.Round(lineGross / (1m + vatDecimalRate), 2, MidpointRounding.AwayFromZero);
                lineVat = Math.Round(lineGross - lineNet, 2, MidpointRounding.AwayFromZero);
                allocatedGross += lineGross;
                allocatedNet += lineNet;
                allocatedVat += lineVat;
            }

            var unitGross = Math.Round(lineGross / qty, 2, MidpointRounding.AwayFromZero);
            var exactUnitReconciles = unitGross * qty == lineGross;
            var baseTitle = !string.IsNullOrWhiteSpace(item.Product?.Name)
                ? $"Najem: {item.Product.Name}"
                : "Usługa wypożyczenia sprzętu sportowego";
            var itemName = SanitizeXmlText(
                !exactUnitReconciles && qty > 1
                    ? $"{baseTitle} ({qty.ToString(CultureInfo.InvariantCulture)} szt.)"
                    : baseTitle);

            lines.Add(new XElement(ns + "FaWiersz",
                new XElement(ns + "NrWierszaFa", (idx + 1).ToString(CultureInfo.InvariantCulture)),
                new XElement(ns + "P_7", itemName),
                new XElement(ns + "P_8A", exactUnitReconciles ? "szt." : "usł."),
                new XElement(ns + "P_8B", exactUnitReconciles ? qty.ToString(CultureInfo.InvariantCulture) : "1"),
                new XElement(ns + "P_9B", FmtMoney(exactUnitReconciles ? unitGross : lineGross)),
                new XElement(ns + "P_11", FmtMoney(lineNet)),
                new XElement(ns + "P_11Vat", FmtMoney(lineVat)),
                new XElement(ns + "P_12", vatCode)));
        }

        return lines;
    }

    public static string EscapeCsvCell(string? raw)
    {
        if (string.IsNullOrEmpty(raw))
        {
            return string.Empty;
        }

        var cleaned = raw.Replace("\r\n", " ", StringComparison.Ordinal)
                         .Replace('\r', ' ')
                         .Replace('\n', ' ')
                         .Trim();

        if (cleaned.Length > 0 && cleaned[0] is '=' or '+' or '-' or '@' or '\t')
        {
            cleaned = "'" + cleaned;
        }

        if (cleaned.Contains(';') || cleaned.Contains('"'))
        {
            return "\"" + cleaned.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
        }

        return cleaned;
    }

    private static string NormalizeVatRateCode(string? vatRate, out decimal decimalRate)
    {
        var trimmed = vatRate?.Trim().ToLowerInvariant() ?? "23%";
        if (trimmed.StartsWith("8", StringComparison.Ordinal))
        {
            decimalRate = 0.08m;
            return "8";
        }

        if (trimmed.StartsWith("zw", StringComparison.Ordinal))
        {
            decimalRate = 0m;
            return "zw";
        }

        decimalRate = 0.23m;
        return "23";
    }

    private static string NormalizeDigits(string? input)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            return string.Empty;
        }

        var trimmed = input.Trim();
        if (trimmed.StartsWith("PL", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[2..];
        }

        var chars = trimmed.Where(char.IsAsciiDigit).ToArray();
        return new string(chars);
    }

    private static string BuildCityLine(string? postalCode, string? city)
    {
        var combined = $"{postalCode?.Trim()} {city?.Trim()}".Trim();
        return string.IsNullOrWhiteSpace(combined) ? "Polska" : combined;
    }

    private static string FmtMoney(decimal value) =>
        value.ToString("0.00", CultureInfo.InvariantCulture);

    private static string SanitizeXmlText(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var sb = new StringBuilder(value.Length);
        foreach (var ch in value.Trim())
        {
            if (XmlConvert.IsXmlChar(ch))
            {
                sb.Append(ch);
            }
        }

        return sb.ToString();
    }
}
