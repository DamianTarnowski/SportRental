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
public sealed class KsefInvoiceExportService(IDbContextFactory<ApplicationDbContext> dbFactory, TimeProvider? clock = null) : IKsefInvoiceExportService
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
        var service = InvoiceRentalSnapshot.Read(invoice);
        var serviceEndLocal = invoice.SaleSnapshot is { } sold ? PolishTimeZone.FromUtc(sold.SoldAtUtc)
            : service is null ? issuedLocal : PolishTimeZone.FromUtc(service.EndDateUtc);

        var vatCode = NormalizeVatRateCode(invoice.VatRate);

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

        foreach (var line in BuildLineElements(ns, invoice, service, vatCode))
        {
            faElement.Add(line);
        }

        var platnosc = new XElement(ns + "Platnosc");
        if (invoice.Status == InvoiceStatus.Paid)
        {
            var paidDate = (invoice.SaleSnapshot?.PaidAtUtc ?? service?.PaidAtUtc) is { } paidUtc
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

        var query = db.Invoices.AsNoTracking().Where(i => i.Status != InvoiceStatus.Cancelled);

        if (fromDate.HasValue)
        {
            var startUtc = PolishTimeZone.ToUtc(fromDate.Value.ToDateTime(TimeOnly.MinValue));
            query = query.Where(i => i.IssuedAtUtc >= startUtc);
        }

        if (toDate.HasValue && toDate.Value < DateOnly.MaxValue)
        {
            var endExclusiveUtc = PolishTimeZone.ToUtc(toDate.Value.AddDays(1).ToDateTime(TimeOnly.MinValue));
            query = query.Where(i => i.IssuedAtUtc < endExclusiveUtc);
        }

        // Avoid bringing full customer records, rental notes and terms into
        // memory. Read one row at a time in the same order as the document.
        var invoices = query.OrderBy(i => i.IssuedAtUtc).ThenBy(i => i.Number)
            .Select(i => new
            {
                i.Number, i.IssuedAtUtc, i.DueAtUtc, i.Status, i.RentalId, i.VatRate,
                i.NetAmount, i.VatAmount, i.GrossAmount, i.RentalSnapshot, i.SaleSnapshot,
                Name = i.BuyerFullName ?? (i.Customer == null ? null : i.Customer.FullName),
                Company = i.BuyerFullName != null ? i.BuyerCompanyName : i.Customer == null ? null : i.Customer.CompanyName,
                Email = i.BuyerFullName != null ? i.BuyerEmail : i.Customer == null ? null : i.Customer.Email,
                Nip = i.BuyerFullName != null ? i.BuyerNip : i.Customer == null ? null : i.Customer.Nip,
                PreviousMethod = i.Rental == null ? null : i.Rental.PaymentMethod
            });
        var count = 0;
        var sb = new StringBuilder();
        sb.AppendLine("NumerFaktury;DataWystawienia;TerminPlatnosci;Status;Nabywca;EmailNabywcy;StawkaVAT;KwotaNettoPLN;KwotaVATPLN;KwotaBruttoPLN;MetodaPlatnosci;IdWynajmu;NipNabywcy;NazwaFirmyNabywcy");

        await foreach (var inv in invoices.AsAsyncEnumerable().WithCancellation(ct))
        {
            count++;
            var issuedLocal = PolishTimeZone.FromUtc(inv.IssuedAtUtc).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var dueLocal = PolishTimeZone.FromUtc(inv.DueAtUtc).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var statusLabel = inv.Status switch
            {
                InvoiceStatus.Paid => "Oplacona",
                InvoiceStatus.Issued => "Wystawiona",
                InvoiceStatus.Draft => "Szkic",
                _ => inv.Status.ToString()
            };
            var buyerLabel = !string.IsNullOrWhiteSpace(inv.Company)
                ? inv.Company
                : (!string.IsNullOrWhiteSpace(inv.Name) ? inv.Name : "Nabywca detaliczny");
            var method = inv.SaleSnapshot is { } sale ? sale.PaymentMethod
                : inv.RentalSnapshot is { } history ? history.PaymentMethod : inv.PreviousMethod;

            sb.Append(EscapeCsvCell(inv.Number)).Append(';')
              .Append(EscapeCsvCell(issuedLocal)).Append(';')
              .Append(EscapeCsvCell(dueLocal)).Append(';')
              .Append(EscapeCsvCell(statusLabel)).Append(';')
              .Append(EscapeCsvCell(buyerLabel)).Append(';')
              .Append(EscapeCsvCell(inv.Email ?? string.Empty)).Append(';')
              .Append(EscapeCsvCell(inv.VatRate)).Append(';')
              .Append(FmtMoney(inv.NetAmount)).Append(';')
              .Append(FmtMoney(inv.VatAmount)).Append(';')
              .Append(FmtMoney(inv.GrossAmount)).Append(';')
              .Append(EscapeCsvCell(method ?? string.Empty)).Append(';')
              .Append(inv.RentalId?.ToString("D")).Append(';')
              .Append(EscapeCsvCell(NormalizeDigits(inv.Nip))).Append(';')
              .Append(EscapeCsvCell(inv.Company ?? string.Empty))
              .AppendLine();
        }

        byte[] csvBytes = [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes(sb.ToString())];
        var periodSuffix = (fromDate, toDate) switch
        {
            ({ } f, { } t) => $"{f:yyyyMMdd}_{t:yyyyMMdd}",
            ({ } f, null) => $"od_{f:yyyyMMdd}",
            (null, { } t) => $"do_{t:yyyyMMdd}",
            _ => (clock ?? TimeProvider.System).WarsawToday.ToString("yyyyMM", CultureInfo.InvariantCulture)
        };

        return (csvBytes, $"rejestr_faktur_vat_{periodSuffix}.csv", count);
    }

    internal static List<XElement> BuildLineElements(
        XNamespace ns,
        Invoice invoice,
        InvoiceRentalSnapshot? service,
        string vatCode)
    {
        const string fallbackTitle = "Usługa wypożyczenia sprzętu sportowego";
        // Towar trafia na fakturę pod własną nazwą. Najem i wysyłka są usługą.
        var items = invoice.SaleSnapshot is { } sale
            ? sale.Lines.Select(l => (Title: l.Name, l.Quantity, l.Subtotal, Unit: l.Service ? "usł." : "szt.")).ToArray()
            : (service?.Items ?? []) is { IsDefaultOrEmpty: false } rented
                ? rented.Select(i => (Title: string.IsNullOrWhiteSpace(i.Name) ? fallbackTitle : $"Najem: {i.Name}", i.Quantity, i.Subtotal, Unit: "szt.")).ToArray()
                : [];
        var rawGrossSum = items.Sum(i => Math.Max(0m, i.Subtotal));
        if (rawGrossSum <= 0m)
        {
            return
            [
                new XElement(ns + "FaWiersz",
                    new XElement(ns + "NrWierszaFa", "1"),
                    new XElement(ns + "P_7", fallbackTitle),
                    new XElement(ns + "P_8A", "usł."),
                    new XElement(ns + "P_8B", "1"),
                    new XElement(ns + "P_9B", FmtMoney(invoice.GrossAmount)),
                    new XElement(ns + "P_11", FmtMoney(invoice.NetAmount)),
                    new XElement(ns + "P_11Vat", FmtMoney(invoice.VatAmount)),
                    new XElement(ns + "P_12", vatCode))
            ];
        }

        var lines = new List<XElement>(items.Length);
        decimal weight = 0m, allocatedGross = 0m, allocatedNet = 0m;

        for (var idx = 0; idx < items.Length; idx++)
        {
            var item = items[idx];
            var qty = Math.Max(1, item.Quantity);

            // Round cumulative shares and subtract the preceding boundary.
            // Independent rounding per item can overdraw the entire invoice
            // before a small final item, especially after an order discount.
            weight += Math.Max(0m, item.Subtotal);
            var grossThroughHere = weight >= rawGrossSum
                ? invoice.GrossAmount
                : Math.Round(invoice.GrossAmount * (weight / rawGrossSum), 2, MidpointRounding.AwayFromZero);
            var netThroughHere = grossThroughHere == invoice.GrossAmount
                ? invoice.NetAmount
                : Math.Round(invoice.NetAmount * (grossThroughHere / invoice.GrossAmount), 2, MidpointRounding.AwayFromZero);
            var lineGross = grossThroughHere - allocatedGross;
            var lineNet = netThroughHere - allocatedNet;
            var lineVat = lineGross - lineNet;
            allocatedGross = grossThroughHere;
            allocatedNet = netThroughHere;

            var unitGross = Math.Round(lineGross / qty, 2, MidpointRounding.AwayFromZero);
            var exactUnitReconciles = unitGross * qty == lineGross;
            var baseTitle = item.Title;
            var itemName = SanitizeXmlText(
                !exactUnitReconciles && qty > 1
                    ? $"{baseTitle} ({qty.ToString(CultureInfo.InvariantCulture)} szt.)"
                    : baseTitle);

            lines.Add(new XElement(ns + "FaWiersz",
                new XElement(ns + "NrWierszaFa", (idx + 1).ToString(CultureInfo.InvariantCulture)),
                new XElement(ns + "P_7", itemName),
                new XElement(ns + "P_8A", exactUnitReconciles ? item.Unit : "usł."),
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

    private static string NormalizeVatRateCode(string? vatRate) => vatRate?.Trim().ToLowerInvariant() switch
    {
        ['8', ..] => "8",
        ['z', 'w', ..] => "zw",
        _ => "23"
    };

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
