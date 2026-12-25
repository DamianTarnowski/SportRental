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
    private readonly TimeProvider _clock;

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
        ITenantProvider? tenantProvider = null,
        TimeProvider? clock = null)
    {
        _dbFactory = dbFactory;
        _storage = storage;
        _logger = logger;
        _tenantProvider = tenantProvider;
        _clock = clock ?? TimeProvider.System;
    }

    public async Task<Invoice> CreateForRentalAsync(Guid rentalId, Guid? tenantId = null, CancellationToken ct = default)
    {
        var scope = ResolveEffectiveTenantId(tenantId);
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var postgres = db.Database.IsNpgsql();
        if (!postgres)
            await InMemoryCounterLock.WaitAsync(ct);
        try
        {
            await using var tx = postgres ? await db.Database.BeginTransactionAsync(ct) : null;
            if (postgres)
            {
                // Both the counter editor and the cancellation workflow update
                // this row. Take the lock before reading any document details.
                // With READ COMMITTED the next statement sees the winning edit.
                await db.Database.ExecuteSqlInterpolatedAsync(
                    $"SELECT 1 FROM \"Rentals\" WHERE \"Id\" = {rentalId} FOR UPDATE", ct);
            }

            var source = await db.Rentals.IgnoreQueryFilters().AsNoTracking()
                .AsSingleQuery()
                .Include(r => r.Customer)
                .Include(r => r.Items).ThenInclude(item => item.Product)
                .Where(r => r.Id == rentalId)
                .Select(r => new
                {
                    Rental = r,
                    Seller = db.CompanyInfos.AsNoTracking().FirstOrDefault(c => c.TenantId == r.TenantId),
                    ShopName = db.Tenants.Where(t => t.Id == r.TenantId).Select(t => t.Name).FirstOrDefault()
                })
                .SingleOrDefaultAsync(ct)
                ?? throw new InvalidOperationException($"Nie znaleziono wynajmu {rentalId}.");
            var rental = source.Rental;
            if (scope.HasValue && scope.Value != rental.TenantId)
                throw new UnauthorizedAccessException("Brak dostępu do wskazanego wynajmu.");
            db.RequireTenant(rental.TenantId);

            if (rental.Customer is null)
                throw new InvalidOperationException("Wynajem musi być powiązany z klientem, aby wystawić fakturę.");
            if (rental.Status == RentalStatus.Cancelled)
                throw new InvalidOperationException("Nie można wystawić faktury VAT dla anulowanego wypożyczenia.");

            var existing = await db.Invoices.FirstOrDefaultAsync(i => i.RentalId == rentalId, ct);
            if (existing is not null)
            {
                if (tx is not null) await tx.CommitAsync(ct);
                return existing;
            }

            var buyer = await ResolveBuyerSnapshotForRentalAsync(db, rental, ct);
            var seller = source.Seller;
            var nowUtc = _clock.GetUtcNow().UtcDateTime;
            var issuedLocal = PolishTimeZone.FromUtc(nowUtc);
            var number = postgres
                ? await AllocateNextNumberAsync(db, rental.TenantId, issuedLocal.Year, ct)
                : await AllocateNextNumberInlineInMemoryAsync(db, rental.TenantId, issuedLocal.Year, ct);

            var gross = rental.TotalAmount;
            var net = Math.Round(gross / (1 + VatRate), 2, MidpointRounding.AwayFromZero);
            var invoice = new Invoice
            {
                Id = Guid.NewGuid(),
                TenantId = rental.TenantId,
                RentalId = rentalId,
                CustomerId = rental.CustomerId,
                Number = FormattableString.Invariant($"FV/{issuedLocal.Year}/{number:D4}"),
                IssuedAtUtc = nowUtc,
                DueAtUtc = PolishTimeZone.ToUtc(issuedLocal.AddDays(14)),
                NetAmount = net,
                VatAmount = Math.Round(gross - net, 2, MidpointRounding.AwayFromZero),
                GrossAmount = gross,
                VatRate = VatLabel,
                Status = RentalGuards.IsRentalPaid(rental) ? InvoiceStatus.Paid : InvoiceStatus.Issued,
                RentalSnapshot = InvoiceRentalSnapshot.Capture(rental),
                BuyerFullName = buyer.FullName,
                BuyerCompanyName = buyer.CompanyName,
                BuyerNip = buyer.Nip,
                BuyerAddress = buyer.Address,
                BuyerEmail = buyer.Email,
                BuyerPhoneNumber = buyer.PhoneNumber,
                SellerName = !string.IsNullOrWhiteSpace(seller?.Name) ? seller.Name : source.ShopName,
                SellerNip = seller?.NIP,
                SellerAddress = seller?.Address,
                SellerPostalCode = seller?.PostalCode,
                SellerCity = seller?.City,
                SellerEmail = seller?.Email,
                SellerPhoneNumber = seller?.PhoneNumber
            };

            db.Invoices.Add(invoice);
            try
            {
                await db.SaveChangesAsync(ct);
                if (tx is not null) await tx.CommitAsync(ct);
            }
            catch (DbUpdateException) when (tx is not null)
            {
                await tx.RollbackAsync(CancellationToken.None);
                await using var check = await _dbFactory.CreateTenantDbContextAsync(rental.TenantId, ct);
                var concurrent = await check.Invoices.AsNoTracking().FirstOrDefaultAsync(i => i.RentalId == rentalId, ct);
                if (concurrent is not null)
                    return concurrent;
                throw;
            }

            _logger.LogInformation(
                "Created invoice {Number} for rental {RentalId} in tenant {TenantId} (gross={Gross}, status={Status})",
                invoice.Number, rentalId, rental.TenantId, gross, invoice.Status);
            return invoice;
        }
        finally
        {
            if (!postgres) InMemoryCounterLock.Release();
        }
    }

    private static async Task<long> AllocateNextNumberAsync(
        ApplicationDbContext db, Guid tenantId, int year, CancellationToken ct)
    {
        // Older ledgers may have no counter, gaps or unrelated suffixes.
        // Read the highest numeric serial, including cancelled documents.
        // Keep the expression aligned with IX_Invoices_Tenant_Series_Serial.
        var prefix = FormattableString.Invariant($"FV/{year}/");
        var counterId = Guid.NewGuid();
        var rows = await db.Database.SqlQuery<long>($$"""
            INSERT INTO "InvoiceCounters" ("Id", "TenantId", "Year", "NextNumber")
            VALUES ({{counterId}}, {{tenantId}}, {{year}}, COALESCE((
                SELECT substring(i."Number" FROM '^FV/[0-9]{4}/([0-9]{1,18})$')::bigint AS serial
                FROM "Invoices" i
                WHERE i."TenantId" = {{tenantId}} AND left(i."Number", 8) = {{prefix}}
                ORDER BY serial DESC NULLS LAST LIMIT 1
            ), 0) + 2)
            ON CONFLICT ("TenantId", "Year")
            DO UPDATE SET "NextNumber" = GREATEST(
                "InvoiceCounters"."NextNumber" + 1, EXCLUDED."NextNumber")
            RETURNING ("NextNumber" - 1) AS "Value"
            """).ToListAsync(ct);
        return rows.Single();
    }

    private static async Task<long> AllocateNextNumberInlineInMemoryAsync(
        ApplicationDbContext db, Guid tenantId, int year, CancellationToken ct)
    {
        var counter = await db.InvoiceCounters
            .FirstOrDefaultAsync(c => c.TenantId == tenantId && c.Year == year, ct);
        var prefix = FormattableString.Invariant($"FV/{year}/");
        var numbers = await db.Invoices.IgnoreQueryFilters()
            .Where(i => i.TenantId == tenantId && i.Number.StartsWith(prefix))
            .Select(i => i.Number).ToListAsync(ct);
        long last = 0;
        foreach (var number in numbers)
        {
            var suffix = number.AsSpan(prefix.Length);
            if (suffix.Length is > 0 and <= 18 &&
                long.TryParse(suffix, NumberStyles.None, CultureInfo.InvariantCulture, out var serial))
                last = Math.Max(last, serial);
        }

        if (counter is null)
        {
            counter = new InvoiceCounter { Id = Guid.NewGuid(), TenantId = tenantId, Year = year };
            db.InvoiceCounters.Add(counter);
        }
        var allocated = Math.Max(counter.NextNumber, last + 1L);
        counter.NextNumber = allocated + 1;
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
                        var sellerNipText = hasFrozenSeller ? inv.SellerNip : company?.NIP;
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
                        text.Span($"{inv.SellerName ?? company?.Name ?? inv.Tenant?.Name ?? "RentSpot"} · dokument wygenerowany w systemie RentSpot").FontSize(7.5f).FontColor(MutedHex);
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

    internal static string BuildLineItemDescription(Invoice inv)
    {
        var shortRentalId = inv.RentalId.ToString("N")[..8].ToUpperInvariant();
        if (InvoiceRentalSnapshot.Read(inv) is not { } service)
            return $"Wynajem sprzętu sportowego (umowa #{shortRentalId})";

        var startLocal = PolishTimeZone.FromUtc(service.StartDateUtc);
        var endLocal = PolishTimeZone.FromUtc(service.EndDateUtc);
        var period = $"{startLocal:dd.MM.yyyy}–{endLocal:dd.MM.yyyy}";

        if (!service.Items.IsDefaultOrEmpty)
        {
            var names = service.Items.Select(item =>
            {
                var name = string.IsNullOrWhiteSpace(item.Name) ? "Sprzęt sportowy" : item.Name;
                return $"{name} ({item.Quantity} szt.)";
            });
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
