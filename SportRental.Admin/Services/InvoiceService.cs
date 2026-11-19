using System.Globalization;
using Microsoft.EntityFrameworkCore;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;
using SportRental.Admin.Services.Documents;
using SportRental.Admin.Services.Guards;
using SportRental.Admin.Services.Storage;
using SportRental.Admin.Services.Time;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;
using SportRental.Infrastructure.Tenancy;

namespace SportRental.Admin.Services;

/// <summary>
/// Faktury VAT (FV/{YYYY}/{NNNN} per tenant per rok podatkowy w strefie Europe/Warsaw).
/// Atomowa alokacja numeru w PostgreSQL przez INSERT ... ON CONFLICT DO UPDATE RETURNING,
/// odporna na wyścigi współbieżne i z pełną izolacją międzytenantową (RequireTenant).
/// </summary>
public interface IInvoiceService
{
    Task<Invoice> CreateForRentalAsync(Guid rentalId, Guid? tenantId = null, CancellationToken ct = default);
    Task<byte[]> GeneratePdfAsync(Guid invoiceId, Guid? tenantId = null, CancellationToken ct = default);
    Task<Invoice?> GetByIdAsync(Guid invoiceId, Guid? tenantId = null, CancellationToken ct = default);
}

public sealed class InvoiceService : IInvoiceService
{
    private static readonly SemaphoreSlim InMemoryCounterLock = new(1, 1);

    private readonly IDbContextFactory<ApplicationDbContext> _dbFactory;
    private readonly IFileStorage _storage;
    private readonly ILogger<InvoiceService> _logger;
    private readonly ITenantProvider? _tenantProvider;

    private const decimal VatRate = 0.23m;
    private const string VatLabel = "23%";

    private const string NavyHex = "#1B2350";
    private const string CoralHex = "#C83645";
    private const string MutedHex = "#475569";
    private const string SurfaceHex = "#F8FAFC";

    public InvoiceService(
        IDbContextFactory<ApplicationDbContext> dbFactory,
        IFileStorage storage,
        ILogger<InvoiceService> logger,
        ITenantProvider? tenantProvider = null)
    {
        _dbFactory = dbFactory;
        _storage = storage;
        _logger = logger;
        _tenantProvider = tenantProvider;
    }

    public async Task<Invoice> CreateForRentalAsync(Guid rentalId, Guid? tenantId = null, CancellationToken ct = default)
    {
        var effectiveTenantId = ResolveEffectiveTenantId(tenantId);

        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        var rental = await db.Rentals
            .IgnoreQueryFilters()
            .Include(r => r.Customer)
            .Include(r => r.Items)
            .FirstOrDefaultAsync(r => r.Id == rentalId, ct)
            ?? throw new InvalidOperationException($"Nie znaleziono wynajmu {rentalId}.");

        if (effectiveTenantId.HasValue && effectiveTenantId.Value != Guid.Empty && rental.TenantId != effectiveTenantId.Value)
            throw new UnauthorizedAccessException("Brak dostępu do wskazanego wynajmu.");

        db.RequireTenant(rental.TenantId);

        if (rental.Customer == null)
            throw new InvalidOperationException("Wynajem musi być powiązany z klientem, aby wystawić fakturę.");

        if (rental.Status == RentalStatus.Cancelled)
            throw new InvalidOperationException("Nie można wystawić faktury VAT dla anulowanego wypożyczenia.");

        var existing = await db.Invoices
            .FirstOrDefaultAsync(i => i.RentalId == rentalId, ct);
        if (existing != null)
            return existing;

        var nowUtc = DateTime.UtcNow;
        var year = PolishTimeZone.FromUtc(nowUtc).Year;
        var gross = rental.TotalAmount;
        var net = Math.Round(gross / (1 + VatRate), 2, MidpointRounding.AwayFromZero);
        var vat = Math.Round(gross - net, 2, MidpointRounding.AwayFromZero);
        var status = RentalGuards.IsRentalPaid(rental) ? InvoiceStatus.Paid : InvoiceStatus.Issued;
        var buyerSnapshot = await ResolveBuyerSnapshotForRentalAsync(db, rental, ct);
        var sellerCompany = await db.CompanyInfos
            .AsNoTracking()
            .FirstOrDefaultAsync(ci => ci.TenantId == rental.TenantId, ct);
        var sellerTenantName = await db.Tenants
            .AsNoTracking()
            .IgnoreQueryFilters()
            .Where(t => t.Id == rental.TenantId)
            .Select(t => t.Name)
            .FirstOrDefaultAsync(ct);
        var sellerName = !string.IsNullOrWhiteSpace(sellerCompany?.Name) ? sellerCompany.Name : sellerTenantName;

        if (db.Database.IsRelational())
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            var lockKey = BitConverter.ToInt64(rentalId.ToByteArray(), 0);
            await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock({lockKey})", ct);

            var existingInTx = await db.Invoices
                .FirstOrDefaultAsync(i => i.RentalId == rentalId, ct);
            if (existingInTx != null)
            {
                await tx.CommitAsync(ct);
                return existingInTx;
            }

            var nextNumber = await AllocateNextNumberAsync(db, rental.TenantId, year, ct);
            var invoiceNumber = $"FV/{year}/{nextNumber:D4}";

            var invoice = new Invoice
            {
                Id = Guid.NewGuid(),
                TenantId = rental.TenantId,
                RentalId = rentalId,
                CustomerId = rental.CustomerId,
                Number = invoiceNumber,
                IssuedAtUtc = nowUtc,
                DueAtUtc = nowUtc.AddDays(14),
                NetAmount = net,
                VatAmount = vat,
                GrossAmount = gross,
                VatRate = VatLabel,
                Status = status,
                BuyerFullName = buyerSnapshot.FullName,
                BuyerCompanyName = buyerSnapshot.CompanyName,
                BuyerNip = buyerSnapshot.Nip,
                BuyerAddress = buyerSnapshot.Address,
                BuyerEmail = buyerSnapshot.Email,
                BuyerPhoneNumber = buyerSnapshot.PhoneNumber,
                SellerName = sellerName,
                SellerNip = sellerCompany?.NIP,
                SellerAddress = sellerCompany?.Address,
                SellerPostalCode = sellerCompany?.PostalCode,
                SellerCity = sellerCompany?.City,
                SellerEmail = sellerCompany?.Email,
                SellerPhoneNumber = sellerCompany?.PhoneNumber
            };

            db.Invoices.Add(invoice);
            try
            {
                await db.SaveChangesAsync(ct);
                await tx.CommitAsync(ct);
            }
            catch (DbUpdateException)
            {
                await tx.RollbackAsync(ct);
                var concurrent = await db.Invoices
                    .AsNoTracking()
                    .FirstOrDefaultAsync(i => i.RentalId == rentalId, ct);
                if (concurrent != null)
                    return concurrent;
                throw;
            }

            _logger.LogInformation(
                "Created invoice {Number} for rental {RentalId} in tenant {TenantId} (gross={Gross}, status={Status})",
                invoiceNumber, rentalId, rental.TenantId, gross, status);

            return invoice;
        }

        await InMemoryCounterLock.WaitAsync(ct);
        try
        {
            var existingInMem = await db.Invoices
                .FirstOrDefaultAsync(i => i.RentalId == rentalId, ct);
            if (existingInMem != null)
                return existingInMem;

            var nextNumber = await AllocateNextNumberInlineInMemoryAsync(db, rental.TenantId, year, ct);
            var invoiceNumber = $"FV/{year}/{nextNumber:D4}";

            var invoice = new Invoice
            {
                Id = Guid.NewGuid(),
                TenantId = rental.TenantId,
                RentalId = rentalId,
                CustomerId = rental.CustomerId,
                Number = invoiceNumber,
                IssuedAtUtc = nowUtc,
                DueAtUtc = nowUtc.AddDays(14),
                NetAmount = net,
                VatAmount = vat,
                GrossAmount = gross,
                VatRate = VatLabel,
                Status = status,
                BuyerFullName = buyerSnapshot.FullName,
                BuyerCompanyName = buyerSnapshot.CompanyName,
                BuyerNip = buyerSnapshot.Nip,
                BuyerAddress = buyerSnapshot.Address,
                BuyerEmail = buyerSnapshot.Email,
                BuyerPhoneNumber = buyerSnapshot.PhoneNumber,
                SellerName = sellerName,
                SellerNip = sellerCompany?.NIP,
                SellerAddress = sellerCompany?.Address,
                SellerPostalCode = sellerCompany?.PostalCode,
                SellerCity = sellerCompany?.City,
                SellerEmail = sellerCompany?.Email,
                SellerPhoneNumber = sellerCompany?.PhoneNumber
            };

            db.Invoices.Add(invoice);
            await db.SaveChangesAsync(ct);

            _logger.LogInformation(
                "Created invoice {Number} for rental {RentalId} in tenant {TenantId} (gross={Gross}, status={Status})",
                invoiceNumber, rentalId, rental.TenantId, gross, status);

            return invoice;
        }
        finally
        {
            InMemoryCounterLock.Release();
        }
    }

    private static async Task<long> AllocateNextNumberAsync(
        ApplicationDbContext db,
        Guid tenantId,
        int year,
        CancellationToken ct)
    {
        if (db.Database.IsRelational())
        {
            var counterId = Guid.NewGuid();
            var prefixPattern = $"FV/{year}/%";
            var rows = await db.Database.SqlQuery<long>($"""
                INSERT INTO "InvoiceCounters" ("Id", "TenantId", "Year", "NextNumber")
                VALUES ({counterId}, {tenantId}, {year}, 2)
                ON CONFLICT ("TenantId", "Year")
                DO UPDATE SET "NextNumber" = GREATEST(
                    "InvoiceCounters"."NextNumber",
                    COALESCE((
                        SELECT COUNT(*) + 1
                        FROM "Invoices" i
                        WHERE i."TenantId" = {tenantId}
                          AND i."Number" LIKE {prefixPattern}
                    ), 1)
                ) + 1
                RETURNING ("NextNumber" - 1) AS "Value"
                """).ToListAsync(ct);
            return rows.Single();
        }

        await InMemoryCounterLock.WaitAsync(ct);
        try
        {
            return await AllocateNextNumberInlineInMemoryAsync(db, tenantId, year, ct);
        }
        finally
        {
            InMemoryCounterLock.Release();
        }
    }

    private static async Task<long> AllocateNextNumberInlineInMemoryAsync(
        ApplicationDbContext db,
        Guid tenantId,
        int year,
        CancellationToken ct)
    {
        var counter = await db.InvoiceCounters
            .FirstOrDefaultAsync(c => c.TenantId == tenantId && c.Year == year, ct);
        var existingCount = await db.Invoices
            .IgnoreQueryFilters()
            .CountAsync(i => i.TenantId == tenantId && i.Number.StartsWith($"FV/{year}/"), ct);

        if (counter == null)
        {
            var firstAllocated = Math.Max(1L, existingCount + 1L);
            counter = new InvoiceCounter
            {
                Id = Guid.NewGuid(),
                TenantId = tenantId,
                Year = year,
                NextNumber = firstAllocated + 1
            };
            db.InvoiceCounters.Add(counter);
            await db.SaveChangesAsync(ct);
            return firstAllocated;
        }

        var allocated = Math.Max(counter.NextNumber, existingCount + 1L);
        counter.NextNumber = allocated + 1;
        await db.SaveChangesAsync(ct);
        return allocated;
    }

    public async Task<Invoice?> GetByIdAsync(Guid invoiceId, Guid? tenantId = null, CancellationToken ct = default)
    {
        var effectiveTenantId = ResolveEffectiveTenantId(tenantId);
        if (!effectiveTenantId.HasValue || effectiveTenantId.Value == Guid.Empty)
            throw new InvalidOperationException("Wymagany kontekst tenanta przy odczycie faktury.");

        await using var db = await _dbFactory.CreateTenantDbContextAsync(effectiveTenantId.Value, ct);
        return await db.Invoices
            .AsNoTracking()
            .Include(i => i.Rental)
                .ThenInclude(r => r!.Items)
                    .ThenInclude(ri => ri.Product)
            .Include(i => i.Customer)
            .Include(i => i.Tenant)
            .FirstOrDefaultAsync(i => i.Id == invoiceId, ct);
    }

    public async Task<byte[]> GeneratePdfAsync(Guid invoiceId, Guid? tenantId = null, CancellationToken ct = default)
    {
        var inv = await GetByIdAsync(invoiceId, tenantId, ct)
            ?? throw new InvalidOperationException($"Nie znaleziono faktury {invoiceId}.");

        await using var db = await _dbFactory.CreateTenantDbContextAsync(inv.TenantId, ct);
        var company = await db.CompanyInfos
            .AsNoTracking()
            .FirstOrDefaultAsync(ci => ci.TenantId == inv.TenantId, ct);

        var issuedLocal = PolishTimeZone.FromUtc(inv.IssuedAtUtc);
        var dueLocal = PolishTimeZone.FromUtc(inv.DueAtUtc);
        var generatedLocal = PolishTimeZone.Now;
        var pl = CultureInfo.GetCultureInfo("pl-PL");

        var itemDescription = BuildLineItemDescription(inv);
        var statusLabel = FormatStatusPl(inv.Status);

        QuestPDF.Settings.License = LicenseType.Community;
        QuestPdfFontRegistrar.EnsureRegistered();

        var doc = Document.Create(c =>
        {
            c.Page(p =>
            {
                p.Size(PageSizes.A4);
                p.Margin(2, Unit.Centimetre);
                p.DefaultTextStyle(t => t
                    .FontFamily(QuestPdfFontRegistrar.FontFamilyName)
                    .FontSize(10)
                    .FontColor("#0F172A"));

                p.Header().Column(col =>
                {
                    col.Item().PaddingBottom(6).Row(brandRow =>
                    {
                        brandRow.RelativeItem().Text(t =>
                        {
                            t.Span("FAKTURA VAT").FontSize(20).Bold().FontColor(NavyHex);
                        });
                        brandRow.ConstantItem(170).AlignRight().Text(t =>
                        {
                            t.Span("RentSpot").FontSize(14).Bold().FontColor(NavyHex);
                            t.Span(".").FontSize(14).Bold().FontColor(CoralHex);
                            t.Span("\nPlatforma najmu sprzętu sportowego").FontSize(8).FontColor(MutedHex);
                        });
                    });
                    col.Item().LineHorizontal(1.2f).LineColor(CoralHex);

                    col.Item().PaddingTop(10).Row(row =>
                    {
                        row.RelativeItem().Column(left =>
                        {
                            left.Item().Text(t => t.Span("Numer faktury:").SemiBold().FontColor(MutedHex));
                            left.Item().PaddingBottom(4).Text(inv.Number).FontSize(14).Bold().FontColor(NavyHex);
                            left.Item().Text(t =>
                            {
                                t.Span("Data wystawienia: ").SemiBold();
                                t.Span($"{issuedLocal:dd.MM.yyyy}");
                            });
                            left.Item().Text(t =>
                            {
                                t.Span("Termin płatności: ").SemiBold();
                                t.Span($"{dueLocal:dd.MM.yyyy}");
                            });
                            left.Item().Text(t =>
                            {
                                t.Span("Status płatności: ").SemiBold();
                                t.Span(statusLabel);
                            });
                            if (!string.IsNullOrWhiteSpace(inv.KsefNumber))
                            {
                                left.Item().PaddingTop(3).Text(t =>
                                {
                                    t.Span("Numer KSeF: ").SemiBold().FontColor(NavyHex);
                                    t.Span(inv.KsefNumber).Bold().FontColor(NavyHex);
                                });
                            }
                        });

                        var hasFrozenSeller = !string.IsNullOrWhiteSpace(inv.SellerName) || !string.IsNullOrWhiteSpace(inv.SellerNip);
                        var sellerNameText = (hasFrozenSeller ? inv.SellerName : company?.Name) ?? inv.Tenant?.Name ?? "Partner RentSpot";
                        var sellerAddrText = hasFrozenSeller ? inv.SellerAddress : company?.Address;
                        var sellerPostalText = hasFrozenSeller ? inv.SellerPostalCode : company?.PostalCode;
                        var sellerCityText = hasFrozenSeller ? inv.SellerCity : company?.City;
                        var sellerNipText = hasFrozenSeller && !string.IsNullOrWhiteSpace(inv.SellerNip) ? inv.SellerNip : company?.NIP;
                        var sellerEmailText = hasFrozenSeller ? inv.SellerEmail : company?.Email;
                        var sellerPhoneText = hasFrozenSeller ? inv.SellerPhoneNumber : company?.PhoneNumber;

                        row.RelativeItem().AlignRight().Column(right =>
                        {
                            right.Item().Text("Sprzedawca:").SemiBold().FontColor(MutedHex);
                            right.Item().Text(sellerNameText).Bold();
                            if (!string.IsNullOrWhiteSpace(sellerAddrText))
                                right.Item().Text(sellerAddrText);
                            if (!string.IsNullOrWhiteSpace(sellerPostalText) || !string.IsNullOrWhiteSpace(sellerCityText))
                                right.Item().Text($"{sellerPostalText} {sellerCityText}".Trim());
                            if (!string.IsNullOrWhiteSpace(sellerNipText))
                                right.Item().Text($"NIP: {sellerNipText}");
                            if (!string.IsNullOrWhiteSpace(sellerEmailText))
                                right.Item().Text(sellerEmailText);
                            if (!string.IsNullOrWhiteSpace(sellerPhoneText))
                                right.Item().Text($"Tel.: {sellerPhoneText}");
                        });
                    });
                    col.Item().PaddingTop(10).LineHorizontal(0.75f).LineColor("#CBD5E1");
                });

                p.Content().PaddingVertical(16).Column(col =>
                {
                    var hasFrozenBuyer = inv.BuyerFullName is not null;
                    var buyerFullName = hasFrozenBuyer ? inv.BuyerFullName : inv.Customer?.FullName;
                    var buyerCompanyName = hasFrozenBuyer ? inv.BuyerCompanyName : inv.Customer?.CompanyName;
                    var buyerNip = hasFrozenBuyer ? inv.BuyerNip : inv.Customer?.Nip;
                    var buyerAddress = hasFrozenBuyer ? inv.BuyerAddress : inv.Customer?.Address;
                    var buyerEmail = hasFrozenBuyer ? inv.BuyerEmail : inv.Customer?.Email;
                    var buyerPhone = hasFrozenBuyer ? inv.BuyerPhoneNumber : inv.Customer?.PhoneNumber;

                    col.Item().PaddingBottom(6).Text("Nabywca:").Bold().FontSize(11).FontColor(NavyHex);
                    if (!string.IsNullOrWhiteSpace(buyerCompanyName))
                    {
                        col.Item().Text(buyerCompanyName).Bold();
                        if (!string.IsNullOrWhiteSpace(buyerFullName) &&
                            !string.Equals(buyerCompanyName.Trim(), buyerFullName.Trim(), StringComparison.OrdinalIgnoreCase))
                        {
                            col.Item().Text($"Osoba kontaktowa: {buyerFullName}").FontColor(MutedHex);
                        }
                    }
                    else
                    {
                        col.Item().Text(buyerFullName ?? "—").Bold();
                    }

                    if (!string.IsNullOrWhiteSpace(buyerNip))
                        col.Item().Text($"NIP: {buyerNip}").SemiBold();
                    if (!string.IsNullOrWhiteSpace(buyerAddress))
                        col.Item().Text(buyerAddress);
                    if (!string.IsNullOrWhiteSpace(buyerEmail))
                        col.Item().Text($"E-mail: {buyerEmail}");
                    if (!string.IsNullOrWhiteSpace(buyerPhone))
                        col.Item().Text($"Tel.: {buyerPhone}");

                    col.Item().PaddingTop(20);

                    col.Item().Table(t =>
                    {
                        t.ColumnsDefinition(cc =>
                        {
                            cc.RelativeColumn(5);
                            cc.ConstantColumn(80);
                            cc.ConstantColumn(55);
                            cc.ConstantColumn(75);
                            cc.ConstantColumn(85);
                        });
                        t.Header(h =>
                        {
                            h.Cell().Background(SurfaceHex).BorderBottom(1).BorderColor("#CBD5E1").Padding(6).Text("Nazwa usługi / towaru").SemiBold().FontColor(NavyHex);
                            h.Cell().Background(SurfaceHex).BorderBottom(1).BorderColor("#CBD5E1").Padding(6).AlignRight().Text("Netto").SemiBold().FontColor(NavyHex);
                            h.Cell().Background(SurfaceHex).BorderBottom(1).BorderColor("#CBD5E1").Padding(6).AlignRight().Text("Stawka").SemiBold().FontColor(NavyHex);
                            h.Cell().Background(SurfaceHex).BorderBottom(1).BorderColor("#CBD5E1").Padding(6).AlignRight().Text("Kwota VAT").SemiBold().FontColor(NavyHex);
                            h.Cell().Background(SurfaceHex).BorderBottom(1).BorderColor("#CBD5E1").Padding(6).AlignRight().Text("Brutto").SemiBold().FontColor(NavyHex);
                        });

                        t.Cell().BorderBottom(0.5f).BorderColor("#E2E8F0").Padding(6).Text(itemDescription);
                        t.Cell().BorderBottom(0.5f).BorderColor("#E2E8F0").Padding(6).AlignRight().Text(inv.NetAmount.ToString("N2", pl) + " zł");
                        t.Cell().BorderBottom(0.5f).BorderColor("#E2E8F0").Padding(6).AlignRight().Text(inv.VatRate);
                        t.Cell().BorderBottom(0.5f).BorderColor("#E2E8F0").Padding(6).AlignRight().Text(inv.VatAmount.ToString("N2", pl) + " zł");
                        t.Cell().BorderBottom(0.5f).BorderColor("#E2E8F0").Padding(6).AlignRight().Text(inv.GrossAmount.ToString("N2", pl) + " zł");

                        t.Cell().Background(SurfaceHex).Padding(6).Text("Razem do zapłaty").Bold().FontColor(NavyHex);
                        t.Cell().Background(SurfaceHex).Padding(6).AlignRight().Text(inv.NetAmount.ToString("N2", pl) + " zł").Bold();
                        t.Cell().Background(SurfaceHex).Padding(6).AlignRight().Text(inv.VatRate).Bold();
                        t.Cell().Background(SurfaceHex).Padding(6).AlignRight().Text(inv.VatAmount.ToString("N2", pl) + " zł").Bold();
                        t.Cell().Background(SurfaceHex).Padding(6).AlignRight().Text(inv.GrossAmount.ToString("N2", pl) + " zł").Bold().FontColor(CoralHex);
                    });
                });

                p.Footer().AlignCenter().Column(footer =>
                {
                    footer.Item().LineHorizontal(0.5f).LineColor("#CBD5E1");
                    footer.Item().PaddingTop(5).Text(text =>
                    {
                        text.Span($"{company?.Name ?? inv.Tenant?.Name ?? "RentSpot"} · dokument wygenerowany w systemie RentSpot").FontSize(7.5f).FontColor(MutedHex);
                        text.Span($"  ·  {generatedLocal:dd.MM.yyyy HH:mm} (Europe/Warsaw)").FontSize(7.5f).FontColor(MutedHex);
                    });
                });
            });
        });

        return doc.GeneratePdf();
    }

    private Guid? ResolveEffectiveTenantId(Guid? explicitTenantId)
    {
        if (explicitTenantId.HasValue && explicitTenantId.Value != Guid.Empty)
            return explicitTenantId.Value;

        var current = _tenantProvider?.GetCurrentTenantId();
        return current.HasValue && current.Value != Guid.Empty ? current : null;
    }

    private static string BuildLineItemDescription(Invoice inv)
    {
        var shortRentalId = inv.RentalId.ToString("N")[..8].ToUpperInvariant();
        if (inv.Rental == null)
            return $"Wynajem sprzętu sportowego (umowa #{shortRentalId})";

        var startLocal = PolishTimeZone.FromUtc(inv.Rental.StartDateUtc);
        var endLocal = PolishTimeZone.FromUtc(inv.Rental.EndDateUtc);
        var period = $"{startLocal:dd.MM.yyyy}–{endLocal:dd.MM.yyyy}";

        if (inv.Rental.Items is { Count: > 0 } items)
        {
            var names = items
                .Select(i =>
                {
                    var name = string.IsNullOrWhiteSpace(i.Product?.Name) ? "Sprzęt sportowy" : i.Product!.Name;
                    return $"{name} ({i.Quantity} szt.)";
                })
                .ToList();
            return $"Wynajem sprzętu sportowego: {string.Join(", ", names)} — umowa #{shortRentalId}, okres {period}";
        }

        return $"Wynajem sprzętu sportowego — umowa #{shortRentalId}, okres {period}";
    }

    private static string FormatStatusPl(InvoiceStatus status) => status switch
    {
        InvoiceStatus.Draft => "Szkic",
        InvoiceStatus.Issued => "Wystawiona",
        InvoiceStatus.Paid => "Opłacona",
        InvoiceStatus.Cancelled => "Anulowana",
        _ => "Wystawiona"
    };

    private sealed record FrozenBuyerSnapshot(
        string FullName,
        string? CompanyName,
        string? Nip,
        string? Address,
        string? Email,
        string? PhoneNumber);

    private static async Task<FrozenBuyerSnapshot> ResolveBuyerSnapshotForRentalAsync(
        ApplicationDbContext db,
        Rental rental,
        CancellationToken ct)
    {
        var customer = rental.Customer!;
        var fullName = customer.FullName;
        var companyName = customer.CompanyName;
        var nip = customer.Nip;
        var address = customer.Address;
        var email = customer.Email;
        var phone = customer.PhoneNumber;

        if (!string.IsNullOrWhiteSpace(rental.IdempotencyKey))
        {
            var payloadJson = await db.CheckoutSessions
                .IgnoreQueryFilters()
                .AsNoTracking()
                .Where(cs => cs.IdempotencyKey == rental.IdempotencyKey)
                .Select(cs => cs.PayloadJson)
                .FirstOrDefaultAsync(ct);

            if (!string.IsNullOrWhiteSpace(payloadJson))
            {
                try
                {
                    var payload = System.Text.Json.JsonSerializer.Deserialize<Payments.CheckoutRentalPayload>(payloadJson);
                    if (payload?.Customer.CustomerId == customer.Id &&
                        !string.IsNullOrWhiteSpace(payload.Customer.FullName))
                    {
                        fullName = payload.Customer.FullName;
                        email = payload.Customer.Email;
                        phone = payload.Customer.PhoneNumber;
                        address = payload.Customer.Address;
                        companyName = payload.SchemaVersion >= 3
                            ? payload.Customer.CompanyName
                            : payload.Customer.CompanyName ?? customer.CompanyName;
                        nip = payload.SchemaVersion >= 3
                            ? payload.Customer.Nip
                            : payload.Customer.Nip ?? customer.Nip;
                    }
                }
                catch (System.Text.Json.JsonException)
                {
                    // Uszkodzony historyczny payload nie blokuje wystawienia faktury z rekordu Customer.
                }
            }
        }

        string? normalizedNip = null;
        if (!string.IsNullOrWhiteSpace(nip))
        {
            normalizedNip = SportRental.Shared.Validation.PolishNipValidator.TryNormalize(nip, out var parsed)
                ? parsed
                : Truncate(nip.Trim(), 16);
        }

        return new FrozenBuyerSnapshot(
            FullName: Truncate(string.IsNullOrWhiteSpace(fullName) ? "Nabywca detaliczny" : fullName.Trim(), 200)!,
            CompanyName: Truncate(TrimOrNull(companyName), 256),
            Nip: normalizedNip,
            Address: Truncate(TrimOrNull(address), 512),
            Email: Truncate(TrimOrNull(email), 256),
            PhoneNumber: Truncate(TrimOrNull(phone), 64));
    }

    private static string? TrimOrNull(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string? Truncate(string? value, int maxLength) =>
        value is null || value.Length <= maxLength ? value : value[..maxLength];
}
