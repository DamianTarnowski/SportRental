using System.Globalization;
using Microsoft.EntityFrameworkCore;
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
    /// <summary>Osobna faktura za towary: są zapłacone z góry, a wynajem dopiero przy odbiorze.</summary>
    Task<Invoice> CreateForSaleOrderAsync(Guid saleOrderId, Guid tenantId, CancellationToken ct = default);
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
            var seller = WithFullData(source.Seller);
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

    public async Task<Invoice> CreateForSaleOrderAsync(Guid saleOrderId, Guid tenantId, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateTenantDbContextAsync(tenantId, ct);
        var postgres = db.Database.IsNpgsql();
        if (!postgres)
            await InMemoryCounterLock.WaitAsync(ct);
        try
        {
            await using var tx = postgres ? await db.Database.BeginTransactionAsync(ct) : null;
            if (postgres)
            {
                // Ta sama kolejność co przy wynajmie: najpierw blokada zamówienia, potem numer.
                await db.Database.ExecuteSqlInterpolatedAsync(
                    $"SELECT 1 FROM \"SaleOrders\" WHERE \"Id\" = {saleOrderId} AND \"TenantId\" = {tenantId} FOR UPDATE", ct);
            }

            var order = await db.SaleOrders.AsNoTracking().Include(o => o.Lines)
                .SingleOrDefaultAsync(o => o.Id == saleOrderId, ct)
                ?? throw new InvalidOperationException("Nie znaleziono zamówienia.");
            if (order.CustomerId is not { } customerId)
                throw new InvalidOperationException("Faktura wymaga klienta. Dopisz towar do jego wynajmu albo wystaw paragon.");

            var existing = await db.Invoices.FirstOrDefaultAsync(i => i.SaleOrderId == saleOrderId, ct);
            if (existing is not null)
            {
                if (tx is not null) await tx.CommitAsync(ct);
                return existing;
            }
            if (!order.Counts || order.PendingRefund is not null)
                throw new InvalidOperationException("Nie można wystawić faktury do zwróconego zamówienia.");

            var seller = WithFullData(await db.CompanyInfos.AsNoTracking().FirstOrDefaultAsync(c => c.TenantId == tenantId, ct));
            var shopName = await db.Tenants.Where(t => t.Id == tenantId).Select(t => t.Name).FirstOrDefaultAsync(ct);
            var nowUtc = _clock.GetUtcNow().UtcDateTime;
            var issuedLocal = PolishTimeZone.FromUtc(nowUtc);
            var number = postgres
                ? await AllocateNextNumberAsync(db, tenantId, issuedLocal.Year, ct)
                : await AllocateNextNumberInlineInMemoryAsync(db, tenantId, issuedLocal.Year, ct);
            var gross = order.TotalAmount;
            var net = Math.Round(gross / (1 + VatRate), 2, MidpointRounding.AwayFromZero);
            var address = order.BuyerAddress ??
                (order.ShippingStreet is null ? null : $"{order.ShippingStreet}, {order.ShippingPostalCode} {order.ShippingCity}");
            var invoice = new Invoice
            {
                Id = Guid.NewGuid(),
                TenantId = tenantId,
                SaleOrderId = saleOrderId,
                CustomerId = customerId,
                Number = FormattableString.Invariant($"FV/{issuedLocal.Year}/{number:D4}"),
                IssuedAtUtc = nowUtc,
                DueAtUtc = PolishTimeZone.ToUtc(issuedLocal),
                NetAmount = net,
                VatAmount = Math.Round(gross - net, 2, MidpointRounding.AwayFromZero),
                GrossAmount = gross,
                VatRate = VatLabel,
                Status = InvoiceStatus.Paid,
                SaleSnapshot = InvoiceSaleSnapshot.Capture(order),
                BuyerFullName = Truncate(TrimOrNull(order.BuyerName) ?? "Nabywca detaliczny", 200),
                BuyerCompanyName = Truncate(TrimOrNull(order.BuyerCompanyName), 256),
                BuyerNip = Truncate(TrimOrNull(order.BuyerNip), 16),
                BuyerAddress = Truncate(TrimOrNull(address), 512),
                BuyerEmail = Truncate(TrimOrNull(order.BuyerEmail), 256),
                BuyerPhoneNumber = Truncate(TrimOrNull(order.BuyerPhone), 64),
                SellerName = !string.IsNullOrWhiteSpace(seller?.Name) ? seller.Name : shopName,
                SellerNip = seller?.NIP,
                SellerAddress = seller?.Address,
                SellerPostalCode = seller?.PostalCode,
                SellerCity = seller?.City,
                SellerEmail = seller?.Email,
                SellerPhoneNumber = seller?.PhoneNumber
            };
            db.Invoices.Add(invoice);
            await db.SaveChangesAsync(ct);
            if (tx is not null) await tx.CommitAsync(ct);
            _logger.LogInformation("Created invoice {Number} for sale order {OrderId} in tenant {TenantId} (gross={Gross})",
                invoice.Number, saleOrderId, tenantId, gross);
            return invoice;
        }
        finally
        {
            if (!postgres) InMemoryCounterLock.Release();
        }
    }

    /// <summary>Faktura bez NIP albo adresu sprzedawcy jest nieważna, a jej numeru nie da się użyć drugi raz.</summary>
    private static CompanyInfo WithFullData(CompanyInfo? seller) =>
        seller is not null && !string.IsNullOrWhiteSpace(seller.NIP) && !string.IsNullOrWhiteSpace(seller.Address)
            ? seller
            : throw new SellerDataMissingException();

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

        var document = InvoiceDocument.Compose(inv, company, BuildLineItemDescription(inv), PolishTimeZone.Now);
        return PdfPrinter.Print(document, $"faktury {inv.Number}", _logger, ct);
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
        if (inv.SaleSnapshot is { } sale)
        {
            var goods = sale.Lines.Select(line => line.Service ? line.Name : $"{line.Name} ({line.Quantity} szt.)");
            return $"Sprzedaż towarów: {string.Join(", ", goods)} — zamówienie {sale.OrderNumber}";
        }

        var shortRentalId = inv.RentalId.GetValueOrDefault().ToString("N")[..8].ToUpperInvariant();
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

/// <summary>Sklep nie podał danych, bez których nie wolno wystawić faktury.</summary>
public sealed class SellerDataMissingException()
    : InvalidOperationException("Uzupełnij NIP i adres firmy w „Ustawieniach firmy”, a potem wystaw fakturę.");
