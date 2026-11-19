using System.Security.Claims;
using SportRental.Admin.Services;
using SportRental.Admin.Services.Auth;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;
using SportRental.Infrastructure.Tenancy;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using SportRental.Admin.Services.Contracts;
using SportRental.Admin.Services.Sms;
using SportRental.Admin.Services.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Authentication;
using System.Data;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Identity;
using System.ComponentModel.DataAnnotations;
using System.Text;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.WebUtilities;
using SportRental.Shared.Legal;
using SportRental.Shared.Identity;
using SportRental.Shared.Time;
using SportRental.Shared.Branding;
using SharedModels = SportRental.Shared.Models;

namespace SportRental.Admin.Api
{
    public static partial class Endpoints
    {
        private static void MapRentalsAndHoldsEndpoints(IEndpointRouteBuilder app, RouteGroupBuilder api)
        {
            // Checkout endpoints for Stripe redirect flow
            MapCheckoutEndpoints(api);
            
            if (app.ServiceProvider.GetRequiredService<IConfiguration>()
                .GetValue<bool>(SmsRoutingSettings.LegacyReplyConfirmationEnabledKey))
            {
#pragma warning disable CS0618 // Deliberately available only through an opt-in legacy flag.
                MapLegacySmsConfirmationEndpoints(api);
#pragma warning restore CS0618
            }

            api.MapPost("/rentals", [Authorize(Roles = "Owner,Employee,SuperAdmin")] async (
                SharedModels.CreateRentalRequest req,
                IDbContextFactory<ApplicationDbContext> dbFactory,
                ITenantProvider tenantProvider,
                IContractGenerator contracts,
                IRentalConfirmationService confirmations,
                IGoogleCalendarService googleCalendar,
                IFileStorage storage,
                ILoggerFactory loggerFactory,
                CancellationToken ct) =>
            {
                var logger = loggerFactory.CreateLogger("RentalEndpoints");
                var tid = tenantProvider.GetCurrentTenantId() ?? Guid.Empty;
                if (tid == Guid.Empty)
                    return Results.Forbid();

                // Walidacja wejścia
                if (req == null)
                    return Results.BadRequest("Brak danych żądania");
                if (req.StartDateUtc >= req.EndDateUtc)
                    return Results.BadRequest("Data zakończenia musi być po dacie rozpoczęcia");
                if (req.Items == null || req.Items.Count == 0)
                    return Results.BadRequest("Brak pozycji wynajmu");
                if (req.Items.Any(i => i.Quantity <= 0))
                    return Results.BadRequest("Ilość w pozycji musi być większa od zera");
                var duplicates = req.Items
                    .GroupBy(i => i.ProductId)
                    .Where(g => g.Count() > 1)
                    .Select(g => g.Key)
                    .ToList();
                if (duplicates.Count > 0)
                    return Results.BadRequest($"Zduplikowane produkty w zamówieniu: {string.Join(", ", duplicates)}");

                await using var db = await dbFactory.CreateTenantDbContextAsync(tid, ct);

                // Weryfikacja istnienia klienta
                var customerExists = await db.Customers.AnyAsync(c => c.Id == req.CustomerId, ct);
                if (!customerExists)
                    return Results.BadRequest("Nie znaleziono klienta");

                // Idempotency: if key provided and a rental exists, return it
                if (!string.IsNullOrWhiteSpace(req.IdempotencyKey))
                {
                    var existing = await db.Rentals
                        .AsNoTracking()
                        .FirstOrDefaultAsync(r => r.TenantId == tid && r.IdempotencyKey == req.IdempotencyKey, ct);
                    if (existing != null)
                    {
                        var existingDiscountAmount = await db.DiscountRedemptions
                            .AsNoTracking()
                            .Where(d => d.RentalId == existing.Id && d.TenantId == tid)
                            .SumAsync(d => (decimal?)d.AppliedAmount, ct) ?? 0m;
                        var existingVoucherAmount = await db.VoucherRedemptions
                            .AsNoTracking()
                            .Where(v => v.RentalId == existing.Id && v.TenantId == tid)
                            .SumAsync(v => (decimal?)v.Amount, ct) ?? 0m;

                        return Results.Created(
                            $"/api/rentals/{existing.Id}",
                            new
                            {
                                existing.Id,
                                existing.TotalAmount,
                                DiscountAmount = existingDiscountAmount,
                                VoucherAmount = existingVoucherAmount,
                                existing.PaidAmount,
                                existing.ContractUrl,
                                Status = existing.Status.ToString(),
                                existing.PaymentStatus
                            });
                    }
                }

                var productIds = req.Items.Select(i => i.ProductId).ToList();
                var productMap = await db.Products
                    .Where(p => productIds.Contains(p.Id))
                    .ToDictionaryAsync(p => p.Id, p => p, ct);
                if (productMap.Count != productIds.Count)
                {
                    var missing = productIds.Where(id => !productMap.ContainsKey(id));
                    return Results.BadRequest($"Nie znaleziono produktów: {string.Join(", ", missing)}");
                }

                if (req.RentalType == SharedModels.RentalTypeDto.Hourly)
                {
                    if (req.HoursRented is not (>= 1 and <= 24))
                        return Results.BadRequest("Wynajem godzinowy musi trwać od 1 do 24 godzin.");
                    if (productMap.Values.Any(p => !p.HourlyPrice.HasValue || p.HourlyPrice.Value <= 0m))
                        return Results.BadRequest("Co najmniej jeden produkt nie jest dostępny w wynajmie godzinowym.");
                }

                var startLocal = SportRental.Admin.Services.Time.PolishTimeZone.FromUtc(req.StartDateUtc);
                var endLocal = SportRental.Admin.Services.Time.PolishTimeZone.FromUtc(req.EndDateUtc);
                var days = Math.Max(1, (int)Math.Ceiling((endLocal - startLocal).TotalDays));

                // Sekcja krytyczna: transakcja Serializable + automatyczny retry 40001
                var (earlyResult, createdRental, createdItems, appliedDiscountAmount, appliedVoucherAmount) =
                    await PostgresSerializationRetry.ExecuteConditionalAsync<(IResult? EarlyResult, Rental? Rental, List<RentalItem>? Items, decimal DiscountAmount, decimal VoucherAmount)>(
                    dbFactory,
                    async (txDb, isPostgres, innerCt) =>
                    {
                        if (!string.IsNullOrWhiteSpace(req.IdempotencyKey))
                        {
                            var existingInTx = await txDb.Rentals
                                .AsNoTracking()
                                .FirstOrDefaultAsync(r => r.TenantId == tid && r.IdempotencyKey == req.IdempotencyKey, innerCt);
                            if (existingInTx != null)
                            {
                                var txExistingDiscount = await txDb.DiscountRedemptions
                                    .AsNoTracking()
                                    .Where(d => d.RentalId == existingInTx.Id && d.TenantId == tid)
                                    .SumAsync(d => (decimal?)d.AppliedAmount, innerCt) ?? 0m;
                                var txExistingVoucher = await txDb.VoucherRedemptions
                                    .AsNoTracking()
                                    .Where(v => v.RentalId == existingInTx.Id && v.TenantId == tid)
                                    .SumAsync(v => (decimal?)v.Amount, innerCt) ?? 0m;

                                var idempotentResult = Results.Created(
                                    $"/api/rentals/{existingInTx.Id}",
                                    new
                                    {
                                        existingInTx.Id,
                                        existingInTx.TotalAmount,
                                        DiscountAmount = txExistingDiscount,
                                        VoucherAmount = txExistingVoucher,
                                        existingInTx.PaidAmount,
                                        existingInTx.ContractUrl,
                                        Status = existingInTx.Status.ToString(),
                                        existingInTx.PaymentStatus
                                    });
                                return ((idempotentResult, null, null, txExistingDiscount, txExistingVoucher), false);
                            }
                        }

                        var txProducts = await txDb.Products
                            .Where(p => productIds.Contains(p.Id))
                            .ToDictionaryAsync(p => p.Id, p => p, innerCt);
                        if (txProducts.Count != productIds.Count)
                        {
                            var missing = productIds.Where(id => !txProducts.ContainsKey(id));
                            return ((Results.BadRequest($"Nie znaleziono produktów: {string.Join(", ", missing)}"), null, null, 0m, 0m), false);
                        }

                        var nowUtc = DateTime.UtcNow;
                        var rental = new Rental
                        {
                            Id = Guid.NewGuid(),
                            TenantId = tid,
                            CustomerId = req.CustomerId,
                            StartDateUtc = req.StartDateUtc,
                            EndDateUtc = req.EndDateUtc,
                            // Pending = „Oczekuje płatności"; endpoint nadaje Confirmed dopiero gdy rabat/voucher pokrył całość.
                            Status = RentalStatus.Pending,
                            Source = RentalSource.InStore, // Wypożyczenie fizyczne przez panel Admin
                            RentalType = (SportRental.Infrastructure.Domain.RentalType)(int)req.RentalType,
                            HoursRented = req.HoursRented,
                            Notes = string.IsNullOrWhiteSpace(req.Notes) ? null : req.Notes.Trim(),
                            CreatedAtUtc = nowUtc,
                            IdempotencyKey = string.IsNullOrWhiteSpace(req.IdempotencyKey) ? null : req.IdempotencyKey
                        };

                        var firstRentalDay = DateOnly.FromDateTime(startLocal);
                        var lastRentalDay = firstRentalDay.AddDays(days - 1);
                        var txPriceRules = req.RentalType == SharedModels.RentalTypeDto.Hourly
                            ? new List<PriceRule>()
                            : await txDb.PriceRules
                                .AsNoTracking()
                                .Where(r => r.TenantId == tid
                                            && productIds.Contains(r.ProductId)
                                            && r.IsActive
                                            && r.FromDate <= lastRentalDay
                                            && r.ToDate >= firstRentalDay)
                                .ToListAsync(innerCt);

                        var items = new List<RentalItem>();
                        decimal subtotalBeforeDiscount = 0;

                        foreach (var it in req.Items)
                        {
                            var product = txProducts[it.ProductId];
                            var isHourly = req.RentalType == SharedModels.RentalTypeDto.Hourly && product.HourlyPrice.HasValue && req.HoursRented.HasValue;

                            var overlappingReservedQty = await txDb.RentalItems
                                .Where(ri => ri.ProductId == it.ProductId)
                                .Join(txDb.Rentals.WhereInventoryBlocking(), ri => ri.RentalId, r => r.Id, (ri, r) => new { ri, r })
                                .Where(x => x.r.TenantId == tid
                                            && x.r.EndDateUtc > req.StartDateUtc
                                            && x.r.StartDateUtc < req.EndDateUtc)
                                .SumAsync(x => (int?)x.ri.Quantity, innerCt) ?? 0;

                            var activeHoldsQty = await txDb.ReservationHolds
                                .Where(h => h.ProductId == it.ProductId
                                            && h.TenantId == tid
                                            && h.ExpiresAtUtc > nowUtc
                                            && h.EndDateUtc > req.StartDateUtc
                                            && h.StartDateUtc < req.EndDateUtc)
                                .SumAsync(h => (int?)h.Quantity, innerCt) ?? 0;

                            if (overlappingReservedQty + activeHoldsQty + it.Quantity > product.AvailableQuantity)
                            {
                                var conflict = Results.Conflict(new
                                {
                                    message = $"Brak dostępności dla produktu {product.Name}. Dostępne: {Math.Max(0, product.AvailableQuantity - overlappingReservedQty)}",
                                    productId = product.Id
                                });
                                return ((conflict, null, null, 0m, 0m), false);
                            }

                            var productRules = txPriceRules.Where(r => r.ProductId == product.Id).ToList();
                            var effectivePricePerDay = isHourly
                                ? product.DailyPrice
                                : Services.PriceCalculator.CalculateEffectiveDailyPrice(product.DailyPrice, firstRentalDay, days, productRules);
                            var subtotal = isHourly
                                ? Math.Round(product.HourlyPrice!.Value * it.Quantity * req.HoursRented!.Value, 2, MidpointRounding.AwayFromZero)
                                : Services.PriceCalculator.CalculateDailySubtotal(product.DailyPrice, it.Quantity, firstRentalDay, days, productRules);
                            items.Add(new RentalItem
                            {
                                Id = Guid.NewGuid(),
                                RentalId = rental.Id,
                                ProductId = product.Id,
                                Quantity = it.Quantity,
                                PricePerDay = effectivePricePerDay,
                                PricePerHour = product.HourlyPrice,
                                Subtotal = subtotal
                            });
                            subtotalBeforeDiscount += subtotal;
                        }

                        var today = DateOnly.FromDateTime(SportRental.Admin.Services.Time.PolishTimeZone.Today);
                        decimal discountAmount = 0m;
                        if (!string.IsNullOrWhiteSpace(req.DiscountCode))
                        {
                            var normDiscount = req.DiscountCode.Trim().ToUpperInvariant();
                            var disc = isPostgres
                                ? await txDb.DiscountCodes
                                    .FromSqlInterpolated($"SELECT * FROM \"DiscountCodes\" WHERE \"TenantId\" = {tid} AND \"Code\" = {normDiscount} FOR UPDATE")
                                    .SingleOrDefaultAsync(innerCt)
                                : await txDb.DiscountCodes
                                    .FirstOrDefaultAsync(d => d.TenantId == tid && d.Code == normDiscount, innerCt);

                            if (disc is null || !disc.IsActive)
                                return ((Results.BadRequest(new { error = "Kod rabatowy jest nieznany lub nieaktywny." }), null, null, 0m, 0m), false);
                            if (disc.ValidFrom.HasValue && today < disc.ValidFrom.Value)
                                return ((Results.BadRequest(new { error = $"Kod rabatowy będzie aktywny od {disc.ValidFrom.Value:dd.MM.yyyy}." }), null, null, 0m, 0m), false);
                            if (disc.ValidTo.HasValue && today > disc.ValidTo.Value)
                                return ((Results.BadRequest(new { error = $"Kod rabatowy wygasł {disc.ValidTo.Value:dd.MM.yyyy}." }), null, null, 0m, 0m), false);
                            if (disc.MaxUses.HasValue && disc.UsedCount >= disc.MaxUses.Value)
                                return ((Results.BadRequest(new { error = "Limit użyć kodu rabatowego został wyczerpany." }), null, null, 0m, 0m), false);
                            if (disc.MinOrderAmount.HasValue && subtotalBeforeDiscount < disc.MinOrderAmount.Value)
                                return ((Results.BadRequest(new { error = $"Minimalna wartość zamówienia dla kodu wynosi {disc.MinOrderAmount.Value:N2} zł." }), null, null, 0m, 0m), false);

                            discountAmount = Payments.PaymentCalculator.ComputeDiscountAmount(disc, subtotalBeforeDiscount);
                            if (discountAmount <= 0m)
                                return ((Results.BadRequest(new { error = "Kod rabatowy nie obniża wartości tego zamówienia." }), null, null, 0m, 0m), false);

                            disc.UsedCount++;
                            txDb.DiscountRedemptions.Add(new DiscountRedemption
                            {
                                Id = Guid.NewGuid(),
                                DiscountCodeId = disc.Id,
                                RentalId = rental.Id,
                                TenantId = tid,
                                RedeemedAtUtc = nowUtc,
                                AppliedAmount = discountAmount
                            });
                        }

                        var totalAfterDiscount = Math.Max(
                            0m,
                            Math.Round(subtotalBeforeDiscount - discountAmount, 2, MidpointRounding.AwayFromZero));

                        decimal voucherAmount = 0m;
                        if (!string.IsNullOrWhiteSpace(req.VoucherCode))
                        {
                            if (totalAfterDiscount <= 0m)
                                return ((Results.BadRequest(new { error = "Cena wynajmu wynosi już 0,00 zł — voucher nie jest potrzebny." }), null, null, 0m, 0m), false);

                            var normVoucher = req.VoucherCode.Trim().ToUpperInvariant();
                            var voucher = isPostgres
                                ? await txDb.Vouchers
                                    .FromSqlInterpolated($"SELECT * FROM \"Vouchers\" WHERE \"TenantId\" = {tid} AND \"Code\" = {normVoucher} FOR UPDATE")
                                    .SingleOrDefaultAsync(innerCt)
                                : await txDb.Vouchers
                                    .FirstOrDefaultAsync(v => v.TenantId == tid && v.Code == normVoucher, innerCt);

                            if (voucher is null || voucher.TenantId != tid)
                                return ((Results.BadRequest(new { error = "Voucher jest nieznany dla tej wypożyczalni." }), null, null, 0m, 0m), false);
                            if (voucher.Status != VoucherStatus.Active)
                                return ((Results.BadRequest(new { error = "Voucher jest nieaktywny lub został już wykorzystany." }), null, null, 0m, 0m), false);
                            if (voucher.ExpiresAt.HasValue && today > voucher.ExpiresAt.Value)
                                return ((Results.BadRequest(new { error = $"Voucher wygasł {voucher.ExpiresAt.Value:dd.MM.yyyy}." }), null, null, 0m, 0m), false);
                            if (voucher.RemainingBalance <= 0m)
                                return ((Results.BadRequest(new { error = "Voucher ma zerowe saldo." }), null, null, 0m, 0m), false);

                            voucherAmount = Math.Min(
                                totalAfterDiscount,
                                Math.Round(voucher.RemainingBalance, 2, MidpointRounding.AwayFromZero));
                            voucher.RemainingBalance = Math.Round(
                                voucher.RemainingBalance - voucherAmount,
                                2,
                                MidpointRounding.AwayFromZero);
                            if (voucher.RemainingBalance <= 0.001m)
                            {
                                voucher.RemainingBalance = 0m;
                                voucher.Status = VoucherStatus.FullyRedeemed;
                            }

                            txDb.VoucherRedemptions.Add(new VoucherRedemption
                            {
                                Id = Guid.NewGuid(),
                                VoucherId = voucher.Id,
                                RentalId = rental.Id,
                                TenantId = tid,
                                RedeemedAtUtc = nowUtc,
                                Amount = voucherAmount
                            });

                            rental.PaidAmount = voucherAmount;
                            rental.PaymentMethod = "Voucher";
                            if (voucherAmount >= totalAfterDiscount)
                            {
                                rental.Status = RentalStatus.Confirmed;
                                rental.PaymentStatus = "VoucherPaid";
                                rental.PaidAtUtc = nowUtc;
                            }
                        }
                        else if (totalAfterDiscount == 0m && discountAmount > 0m)
                        {
                            rental.Status = RentalStatus.Confirmed;
                            rental.PaymentStatus = "DiscountCovered";
                            rental.PaidAtUtc = nowUtc;
                        }

                        rental.TotalAmount = totalAfterDiscount;
                        await txDb.Rentals.AddAsync(rental, innerCt);
                        await txDb.RentalItems.AddRangeAsync(items, innerCt);
                        await txDb.SaveChangesAsync(innerCt);

                        return ((null, rental, items, discountAmount, voucherAmount), true);
                    },
                    tenantId: tid,
                    cancellationToken: ct);

                if (earlyResult is not null)
                {
                    return earlyResult;
                }

                var committedRental = createdRental!;
                var committedItems = createdItems!;

                // Po commit: generowanie PDF i aktualizacja URL umowy (poza transakcją i blokadami)
                var customer = await db.Customers.FirstAsync(c => c.Id == committedRental.CustomerId, ct);
                var companyInfo = await db.CompanyInfos
                    .Include(ci => ci.Tenant)
                    .FirstOrDefaultAsync(ci => ci.TenantId == committedRental.TenantId, ct);
                var template = await db.ContractTemplates.FirstOrDefaultAsync(ctpl => ctpl.TenantId == committedRental.TenantId, ct);

                byte[] pdf = template == null
                    ? await contracts.GenerateRentalContractAsync(committedRental, committedItems, customer, productMap.Values, companyInfo)
                    : await contracts.GenerateRentalContractAsync(template.Content, committedRental, committedItems, customer, productMap.Values, companyInfo);
                var relativePath = $"contracts/{committedRental.TenantId}/{committedRental.Id}.pdf";
                var storageReference = await storage.SavePrivateAsync(relativePath, pdf);

                var persistedRental = await db.Rentals.FirstAsync(r => r.Id == committedRental.Id, ct);
                persistedRental.ContractUrl = storageReference;
                committedRental.ContractUrl = storageReference;
                await db.SaveChangesAsync(ct);

                var demoState = await db.Tenants.IgnoreQueryFilters()
                    .Where(t => t.Id == tid)
                    .Select(t => (bool?)t.IsDemo)
                    .FirstOrDefaultAsync(ct);
                var isDemoTenant = demoState ?? true;

                if (!isDemoTenant && !string.IsNullOrWhiteSpace(customer.Email))
                {
                    try
                    {
                        await contracts.SendRentalConfirmationEmailAsync(
                            persistedRental, committedItems, customer, productMap.Values, companyInfo,
                            template?.Content);
                        persistedRental.IsEmailSent = true;
                        await db.SaveChangesAsync(ct);
                    }
                    catch (Exception ex)
                    {
                        logger.LogWarning(ex,
                            "Wysyłka umowy e-mailem nie powiodła się dla wynajmu {RentalId}",
                            persistedRental.Id);
                    }
                }

                if (!isDemoTenant
                    && companyInfo?.SmsConfirmationEnabled == true
                    && (!string.IsNullOrWhiteSpace(customer.PhoneNumber)
                        || !string.IsNullOrWhiteSpace(customer.Email)))
                {
                    try
                    {
                        var token = await confirmations.CreateConfirmationForTenantAsync(tid, persistedRental.Id);
                        var delivery = await confirmations.SendConfirmationLinkForTenantAsync(
                            tid, persistedRental.Id, token);
                        if (!delivery.AnySent)
                        {
                            logger.LogWarning(
                                "Nie udało się wysłać linku potwierdzenia dla wynajmu {RentalId}",
                                persistedRental.Id);
                        }
                    }
                    catch (Exception ex)
                    {
                        logger.LogWarning(ex,
                            "Wysyłka linku potwierdzenia nie powiodła się dla wynajmu {RentalId}",
                            persistedRental.Id);
                    }
                }

                if (!isDemoTenant)
                {
                    try
                    {
                        await googleCalendar.SyncRentalAsync(persistedRental.Id, CancellationToken.None);
                    }
                    catch (Exception ex)
                    {
                        logger.LogWarning(
                            ex,
                            "Synchronizacja Google Calendar nie powiodła się dla wynajmu {RentalId}",
                            persistedRental.Id);
                    }
                }

                return Results.Created(
                    $"/api/rentals/{persistedRental.Id}",
                    new
                    {
                        persistedRental.Id,
                        persistedRental.TotalAmount,
                        DiscountAmount = appliedDiscountAmount,
                        VoucherAmount = appliedVoucherAmount,
                        persistedRental.PaidAmount,
                        persistedRental.ContractUrl,
                        Status = persistedRental.Status.ToString(),
                        persistedRental.PaymentStatus
                    });
            });

            api.MapGet("/contracts/{id:guid}", [Authorize] async (Guid id, IDbContextFactory<ApplicationDbContext> dbFactory, IFileStorage storage, ClaimsPrincipal user) =>
            {
                // SEC: ownership check. Bez tego query filter `TenantId == null || ...`
                // pozwalał komuś z tenanta A pobrać kontrakt B podając jego rental Id.
                var (callerTenant, callerIsSuperAdmin) = ResolveTenantContext(user);
                if (callerTenant == Guid.Empty && !callerIsSuperAdmin) return Results.Forbid();

                await using var db = await dbFactory.CreateDbContextAsync();
                var rental = await db.Rentals.IgnoreQueryFilters().FirstOrDefaultAsync(r => r.Id == id);
                if (rental == null || string.IsNullOrWhiteSpace(rental.ContractUrl))
                    return Results.NotFound();
                if (!callerIsSuperAdmin && rental.TenantId != callerTenant)
                    return Results.NotFound(); // 404 zamiast 403 — nie ujawniamy istnienia rekordu cross-tenant

                var sasUrl = await storage.GetPrivateReadUrlAsync(rental.ContractUrl, TimeSpan.FromMinutes(10));
                return Results.Redirect(sasUrl);
            });

            // Faza 9a — walidacja kodu rabatowego (publiczny endpoint do checkout client)
            api.MapPost("/discount-codes/validate", [AllowAnonymous] async (
                SportRental.Shared.Models.DiscountValidateRequest req,
                SportRental.Admin.Services.IDiscountService discounts,
                CancellationToken ct) =>
            {
                if (req == null || string.IsNullOrWhiteSpace(req.Code) || req.TenantId == Guid.Empty)
                    return Results.BadRequest(new { error = "Niepełne dane." });
                var r = await discounts.ValidateAsync(req.TenantId, req.Code, req.OrderAmount, ct);
                return Results.Ok(new { isValid = r.IsValid, discountAmount = r.DiscountAmount, reason = r.Reason });
            }).RequireRateLimiting("api");

            // Faza 9b — walidacja vouchera (fail-closed per tenant)
            api.MapPost("/vouchers/validate", [AllowAnonymous] async (
                SportRental.Shared.Models.VoucherValidateRequest req,
                SportRental.Admin.Services.IVoucherService vouchers,
                CancellationToken ct) =>
            {
                if (req == null || string.IsNullOrWhiteSpace(req.Code) || !req.TenantId.HasValue || req.TenantId.Value == Guid.Empty)
                    return Results.BadRequest(new { error = "Pusty kod lub nieprawidłowy tenant." });
                var r = await vouchers.ValidateAsync(req.Code, ct, req.TenantId.Value);
                return Results.Ok(new { isValid = r.IsValid, remainingBalance = r.RemainingBalance, reason = r.Reason });
            }).RequireRateLimiting("api");

            // Faza 9c — Google Calendar OAuth flow (admin redirect → Google → callback z podpisanym i wygasającym state)
            api.MapGet("/google-calendar/connect", [Authorize(AuthenticationSchemes = ApiAuthSchemes, Roles = "Owner,SuperAdmin")] async (
                HttpRequest request,
                ClaimsPrincipal user,
                IDataProtectionProvider dataProtection,
                IDbContextFactory<ApplicationDbContext> dbFactory,
                SportRental.Admin.Services.IGoogleCalendarService gcal,
                ITenantProvider tenantProvider,
                CancellationToken ct) =>
            {
                var tenantId = tenantProvider.GetCurrentTenantId();
                if (tenantId == null || tenantId == Guid.Empty)
                    return Results.BadRequest(new { error = "Brak tenanta." });

                var userId = user.FindFirstValue(ClaimTypes.NameIdentifier);
                if (string.IsNullOrWhiteSpace(userId))
                    return Results.Unauthorized();

                await using (var db = await dbFactory.CreateDbContextAsync(ct))
                {
                    var isDemo = await db.Tenants
                        .IgnoreQueryFilters()
                        .AsNoTracking()
                        .Where(t => t.Id == tenantId.Value)
                        .Select(t => (bool?)t.IsDemo)
                        .FirstOrDefaultAsync(ct) ?? true;
                    if (isDemo)
                        return Results.Json(new { error = "Integracja Google Calendar jest wyłączona w trybie demo." }, statusCode: StatusCodes.Status403Forbidden);
                }

                var protector = dataProtection
                    .CreateProtector(GoogleCalendarStateProtectorPurpose)
                    .ToTimeLimitedDataProtector();
                var protectedState = protector.Protect($"{tenantId.Value:N}:{userId}", TimeSpan.FromMinutes(15));
                var redirectUri = $"{request.Scheme}://{request.Host}/api/google-calendar/callback";
                return Results.Redirect(gcal.BuildAuthorizationUrl(redirectUri, tenantId.Value, protectedState));
            });

            api.MapGet("/google-calendar/callback", [Authorize(AuthenticationSchemes = ApiAuthSchemes, Roles = "Owner,SuperAdmin")] async (
                HttpRequest request,
                ClaimsPrincipal user,
                IDataProtectionProvider dataProtection,
                IDbContextFactory<ApplicationDbContext> dbFactory,
                ILoggerFactory loggerFactory,
                string? code,
                string? state,
                string? error,
                SportRental.Admin.Services.IGoogleCalendarService gcal,
                CancellationToken ct) =>
            {
                if (!string.IsNullOrWhiteSpace(error))
                {
                    var safeErrorCode = string.Equals(error, "access_denied", StringComparison.OrdinalIgnoreCase)
                        ? "oauth_denied"
                        : "oauth_error";
                    return Results.Redirect("/admin/google-calendar?error=" + safeErrorCode);
                }
                if (string.IsNullOrWhiteSpace(code) || string.IsNullOrWhiteSpace(state))
                    return Results.BadRequest(new { error = "Brak code lub state." });

                var protector = dataProtection
                    .CreateProtector(GoogleCalendarStateProtectorPurpose)
                    .ToTimeLimitedDataProtector();

                string unprotected;
                try
                {
                    unprotected = protector.Unprotect(state);
                }
                catch (CryptographicException)
                {
                    return Results.BadRequest(new { error = "Niepoprawny lub wygasły parametr state." });
                }

                var parts = unprotected.Split(':', 2);
                if (parts.Length != 2 ||
                    !Guid.TryParseExact(parts[0], "N", out var tenantId) ||
                    tenantId == Guid.Empty)
                {
                    return Results.BadRequest(new { error = "Niepoprawny state." });
                }

                var currentUserId = user.FindFirstValue(ClaimTypes.NameIdentifier);
                if (string.IsNullOrWhiteSpace(currentUserId) ||
                    !string.Equals(parts[1], currentUserId, StringComparison.Ordinal))
                {
                    return Results.BadRequest(new { error = "Niepoprawny lub wygasły parametr state." });
                }

                var (callerTenant, callerIsSuperAdmin) = ResolveTenantContext(user);
                if (!callerIsSuperAdmin && callerTenant != tenantId)
                {
                    return Results.Forbid();
                }

                await using (var db = await dbFactory.CreateDbContextAsync(ct))
                {
                    var isDemo = await db.Tenants
                        .IgnoreQueryFilters()
                        .AsNoTracking()
                        .Where(t => t.Id == tenantId)
                        .Select(t => (bool?)t.IsDemo)
                        .FirstOrDefaultAsync(ct) ?? true;
                    if (isDemo)
                        return Results.Json(new { error = "Integracja Google Calendar jest wyłączona w trybie demo." }, statusCode: StatusCodes.Status403Forbidden);
                }

                var redirectUri = $"{request.Scheme}://{request.Host}/api/google-calendar/callback";
                try
                {
                    await gcal.ConnectTenantAsync(tenantId, code, redirectUri, ct);
                    return Results.Redirect("/admin/google-calendar?connected=1");
                }
                catch (Exception ex)
                {
                    var logger = loggerFactory.CreateLogger("GoogleCalendarOAuthCallback");
                    logger.LogWarning(ex, "Wymiana kodu OAuth Google Calendar nie powiodła się dla tenanta {TenantId}", tenantId);
                    var errorCode = ex.Message.Contains("refresh_token", StringComparison.OrdinalIgnoreCase)
                        ? "missing_refresh_token"
                        : "token_exchange_failed";
                    return Results.Redirect("/admin/google-calendar?error=" + errorCode);
                }
            });

            // Faza 8c — faktury VAT
            // POST /api/rentals/{id}/invoice — wystawia fakturę dla wynajmu (idempotent przez aktywną fakturę (TenantId, RentalId) i transakcję)
            api.MapPost("/rentals/{id:guid}/invoice", [Authorize(Roles = "Owner,Employee,SuperAdmin")] async (
                Guid id,
                IDbContextFactory<ApplicationDbContext> dbFactory,
                SportRental.Admin.Services.IInvoiceService invoices,
                SportRental.Admin.Services.Invoices.Ksef.IKsefSubmissionService ksefService,
                Kombajn.AspNetCore.KombajnErrorReporter errorReporter,
                ILoggerFactory loggerFactory,
                ClaimsPrincipal user,
                CancellationToken ct) =>
            {
                var (callerTenant, callerIsSuperAdmin) = ResolveTenantContext(user);
                if (callerTenant == Guid.Empty && !callerIsSuperAdmin) return Results.Forbid();

                await using var db = await dbFactory.CreateDbContextAsync(ct);
                var rental = await db.Rentals.IgnoreQueryFilters().FirstOrDefaultAsync(r => r.Id == id, ct);
                if (rental == null) return Results.NotFound();
                if (!callerIsSuperAdmin && rental.TenantId != callerTenant) return Results.NotFound();

                var existing = await db.Invoices.IgnoreQueryFilters()
                    .FirstOrDefaultAsync(i => i.RentalId == id && i.Status != InvoiceStatus.Cancelled, ct);
                if (existing != null)
                {
                    return Results.Ok(new
                    {
                        id = existing.Id,
                        number = existing.Number,
                        status = existing.Status.ToString(),
                        ksefStatus = existing.KsefStatus.ToString(),
                        ksefNumber = existing.KsefNumber
                    });
                }

                if (rental.Status == RentalStatus.Cancelled)
                {
                    const string msg = "Nie można wystawić faktury VAT dla anulowanego wypożyczenia.";
                    errorReporter.ReportRefusal("invoice.create.cancelled_rental", msg);
                    return Results.Conflict(new { error = msg, code = "invoice.create.cancelled_rental" });
                }

                var inv = await invoices.CreateForRentalAsync(id, rental.TenantId, ct);

                var ksefStatus = inv.KsefStatus.ToString();
                var ksefNumber = inv.KsefNumber;
                try
                {
                    Guid? actorId = Guid.TryParse(user.FindFirstValue(ClaimTypes.NameIdentifier), out var uid) ? uid : null;
                    var submitted = await ksefService.TryAutoSendIfEnabledAsync(inv.Id, rental.TenantId, actorId, user.Identity?.Name, ct);
                    if (submitted is not null)
                    {
                        ksefStatus = submitted.Status;
                        ksefNumber = submitted.KsefNumber;
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    loggerFactory.CreateLogger("KsefAutoSend")
                        .LogWarning(ex, "Automatyczna wysyłka faktury {InvoiceId} do KSeF 2.0 nie powiodła się — faktura pozostaje wystawiona lokalnie do ponowienia.", inv.Id);
                    ksefStatus = nameof(KsefSubmissionStatus.Error);
                }

                return Results.Created($"/api/invoices/{inv.Id}", new
                {
                    id = inv.Id,
                    number = inv.Number,
                    status = inv.Status.ToString(),
                    ksefStatus,
                    ksefNumber
                });
            });

            // GET /api/invoices/{id}/pdf — pobierz PDF
            api.MapGet("/invoices/{id:guid}/pdf", [Authorize] async (
                Guid id,
                IDbContextFactory<ApplicationDbContext> dbFactory,
                SportRental.Admin.Services.IInvoiceService invoices,
                ClaimsPrincipal user) =>
            {
                var (callerTenant, callerIsSuperAdmin) = ResolveTenantContext(user);
                if (callerTenant == Guid.Empty && !callerIsSuperAdmin) return Results.Forbid();

                await using var db = await dbFactory.CreateDbContextAsync();
                var inv = await db.Invoices.IgnoreQueryFilters().FirstOrDefaultAsync(i => i.Id == id);
                if (inv == null) return Results.NotFound();
                if (!callerIsSuperAdmin && inv.TenantId != callerTenant) return Results.NotFound();

                var pdf = await invoices.GeneratePdfAsync(id, inv.TenantId);
                return Results.File(pdf, "application/pdf", fileDownloadName: $"{inv.Number.Replace('/', '_')}.pdf");
            });

            // GET /api/invoices/{id}/ksef-xml — eksport faktury VAT do ustrukturyzowanego formatu KSeF FA(3) XML
            api.MapGet("/invoices/{id:guid}/ksef-xml", [Authorize(Roles = "Owner,Employee,SuperAdmin")] async (
                Guid id,
                IDbContextFactory<ApplicationDbContext> dbFactory,
                SportRental.Admin.Services.Invoices.IKsefInvoiceExportService ksefExport,
                SportRental.Admin.Services.Logging.IAuditLogger auditLogger,
                ClaimsPrincipal user,
                CancellationToken ct) =>
            {
                var (callerTenant, callerIsSuperAdmin) = ResolveTenantContext(user);
                if (callerTenant == Guid.Empty && !callerIsSuperAdmin) return Results.Forbid();

                await using var db = await dbFactory.CreateDbContextAsync(ct);
                var inv = await db.Invoices.AsNoTracking().IgnoreQueryFilters().FirstOrDefaultAsync(i => i.Id == id, ct);
                if (inv == null) return Results.NotFound();
                if (!callerIsSuperAdmin && inv.TenantId != callerTenant) return Results.NotFound();

                try
                {
                    var (xmlBytes, fileName, number) = await ksefExport.GenerateKsefFa3XmlAsync(id, inv.TenantId, ct);
                    Guid? actorId = Guid.TryParse(user.FindFirstValue(ClaimTypes.NameIdentifier), out var uid) ? uid : null;
                    await auditLogger.LogTenantActionAsync(
                        tenantId: inv.TenantId,
                        action: "Invoice.ExportedKsefXml",
                        entityType: "Invoice",
                        entityId: id,
                        message: $"Wyeksportowano fakturę {number} do KSeF FA(3) XML",
                        actorUserId: actorId,
                        actorName: user.Identity?.Name,
                        cancellationToken: ct);

                    return Results.File(xmlBytes, "application/xml; charset=utf-8", fileDownloadName: fileName);
                }
                catch (InvalidOperationException ex)
                {
                    return Results.UnprocessableEntity(new { error = ex.Message });
                }
            });

            // === KSeF 2.0 (API v2 MF — konfiguracja per-tenant, test łączności, wysyłka sesyjna i UPO) ===
            api.MapGet("/ksef/config", [Authorize(Roles = "Owner,SuperAdmin")] async (
                Guid? tenantId,
                SportRental.Admin.Services.Invoices.Ksef.IKsefSubmissionService ksefService,
                ClaimsPrincipal user,
                CancellationToken ct) =>
            {
                var (callerTenant, callerIsSuperAdmin) = ResolveTenantContext(user);
                var targetTenant = callerIsSuperAdmin && tenantId is { } explicitTid && explicitTid != Guid.Empty
                    ? explicitTid
                    : callerTenant;
                if (targetTenant == Guid.Empty) return Results.Forbid();

                var summary = await ksefService.GetConfigSummaryAsync(targetTenant, ct);
                return Results.Ok(summary);
            });

            api.MapPut("/ksef/config", [Authorize(Roles = "Owner,SuperAdmin")] async (
                SportRental.Shared.Models.SaveKsefConfigRequest request,
                Guid? tenantId,
                SportRental.Admin.Services.Invoices.Ksef.IKsefSubmissionService ksefService,
                Kombajn.AspNetCore.KombajnErrorReporter errorReporter,
                ClaimsPrincipal user,
                CancellationToken ct) =>
            {
                var (callerTenant, callerIsSuperAdmin) = ResolveTenantContext(user);
                var targetTenant = callerIsSuperAdmin && tenantId is { } explicitTid && explicitTid != Guid.Empty
                    ? explicitTid
                    : callerTenant;
                if (targetTenant == Guid.Empty) return Results.Forbid();

                try
                {
                    Guid? actorId = Guid.TryParse(user.FindFirstValue(ClaimTypes.NameIdentifier), out var uid) ? uid : null;
                    var summary = await ksefService.SaveConfigAsync(targetTenant, request, actorId, user.Identity?.Name, ct);
                    return Results.Ok(summary);
                }
                catch (SportRental.Admin.Services.Invoices.Ksef.KsefBusinessRefusalException ex)
                {
                    errorReporter.ReportRefusal(ex.Code, ex.Message);
                    return Results.Json(new { error = ex.Message, code = ex.Code }, statusCode: ex.HttpStatusCode);
                }
            });

            api.MapPost("/ksef/test-connection", [Authorize(Roles = "Owner,SuperAdmin")] async (
                Guid? tenantId,
                SportRental.Admin.Services.Invoices.Ksef.IKsefSubmissionService ksefService,
                Kombajn.AspNetCore.KombajnErrorReporter errorReporter,
                ClaimsPrincipal user,
                CancellationToken ct) =>
            {
                var (callerTenant, callerIsSuperAdmin) = ResolveTenantContext(user);
                var targetTenant = callerIsSuperAdmin && tenantId is { } explicitTid && explicitTid != Guid.Empty
                    ? explicitTid
                    : callerTenant;
                if (targetTenant == Guid.Empty) return Results.Forbid();

                try
                {
                    Guid? actorId = Guid.TryParse(user.FindFirstValue(ClaimTypes.NameIdentifier), out var uid) ? uid : null;
                    var result = await ksefService.TestConnectionAsync(targetTenant, actorId, user.Identity?.Name, ct);
                    return Results.Ok(result);
                }
                catch (SportRental.Admin.Services.Invoices.Ksef.KsefBusinessRefusalException ex)
                {
                    errorReporter.ReportRefusal(ex.Code, ex.Message);
                    return Results.Json(new { error = ex.Message, code = ex.Code }, statusCode: ex.HttpStatusCode);
                }
            });

            api.MapPost("/invoices/{id:guid}/ksef-send", [Authorize(Roles = "Owner,Employee,SuperAdmin")] async (
                Guid id,
                IDbContextFactory<ApplicationDbContext> dbFactory,
                SportRental.Admin.Services.Invoices.Ksef.IKsefSubmissionService ksefService,
                Kombajn.AspNetCore.KombajnErrorReporter errorReporter,
                ClaimsPrincipal user,
                CancellationToken ct) =>
            {
                var (callerTenant, callerIsSuperAdmin) = ResolveTenantContext(user);
                if (callerTenant == Guid.Empty && !callerIsSuperAdmin) return Results.Forbid();

                await using var db = await dbFactory.CreateDbContextAsync(ct);
                var inv = await db.Invoices.AsNoTracking().IgnoreQueryFilters().FirstOrDefaultAsync(i => i.Id == id, ct);
                if (inv is null) return Results.NotFound();
                if (!callerIsSuperAdmin && inv.TenantId != callerTenant) return Results.NotFound();

                try
                {
                    Guid? actorId = Guid.TryParse(user.FindFirstValue(ClaimTypes.NameIdentifier), out var uid) ? uid : null;
                    var result = await ksefService.SubmitInvoiceAsync(id, inv.TenantId, actorId, user.Identity?.Name, ct);
                    return Results.Ok(result);
                }
                catch (SportRental.Admin.Services.Invoices.Ksef.KsefBusinessRefusalException ex)
                {
                    errorReporter.ReportRefusal(ex.Code, ex.Message);
                    return Results.Json(new { error = ex.Message, code = ex.Code }, statusCode: ex.HttpStatusCode);
                }
                catch (SportRental.Admin.Services.Invoices.Ksef.KsefApiException ex)
                {
                    return Results.Json(
                        new { error = ex.Message, code = "ksef.gateway_error", ksefStatusCode = ex.KsefStatusCode },
                        statusCode: StatusCodes.Status502BadGateway);
                }
                catch (HttpRequestException ex)
                {
                    return Results.Json(
                        new { error = $"Błąd sieciowy połączenia z bramką KSeF 2.0: {ex.Message}", code = "ksef.gateway_error" },
                        statusCode: StatusCodes.Status502BadGateway);
                }
                catch (TaskCanceledException) when (!ct.IsCancellationRequested)
                {
                    return Results.Json(
                        new { error = "Przekroczono czas odpowiedzi bramki KSeF 2.0 — zweryfikuj status faktury przed ponowieniem.", code = "ksef.gateway_timeout" },
                        statusCode: StatusCodes.Status504GatewayTimeout);
                }
                catch (InvalidOperationException ex)
                {
                    return Results.UnprocessableEntity(new { error = ex.Message });
                }
            });

            api.MapPost("/invoices/{id:guid}/ksef-refresh", [Authorize(Roles = "Owner,Employee,SuperAdmin")] async (
                Guid id,
                IDbContextFactory<ApplicationDbContext> dbFactory,
                SportRental.Admin.Services.Invoices.Ksef.IKsefSubmissionService ksefService,
                Kombajn.AspNetCore.KombajnErrorReporter errorReporter,
                ClaimsPrincipal user,
                CancellationToken ct) =>
            {
                var (callerTenant, callerIsSuperAdmin) = ResolveTenantContext(user);
                if (callerTenant == Guid.Empty && !callerIsSuperAdmin) return Results.Forbid();

                await using var db = await dbFactory.CreateDbContextAsync(ct);
                var inv = await db.Invoices.AsNoTracking().IgnoreQueryFilters().FirstOrDefaultAsync(i => i.Id == id, ct);
                if (inv is null) return Results.NotFound();
                if (!callerIsSuperAdmin && inv.TenantId != callerTenant) return Results.NotFound();

                try
                {
                    Guid? actorId = Guid.TryParse(user.FindFirstValue(ClaimTypes.NameIdentifier), out var uid) ? uid : null;
                    var result = await ksefService.RefreshInvoiceStatusAsync(id, inv.TenantId, actorId, user.Identity?.Name, ct);
                    return Results.Ok(result);
                }
                catch (SportRental.Admin.Services.Invoices.Ksef.KsefBusinessRefusalException ex)
                {
                    errorReporter.ReportRefusal(ex.Code, ex.Message);
                    return Results.Json(new { error = ex.Message, code = ex.Code }, statusCode: ex.HttpStatusCode);
                }
                catch (SportRental.Admin.Services.Invoices.Ksef.KsefApiException ex)
                {
                    return Results.Json(
                        new { error = ex.Message, code = "ksef.gateway_error", ksefStatusCode = ex.KsefStatusCode },
                        statusCode: StatusCodes.Status502BadGateway);
                }
                catch (HttpRequestException ex)
                {
                    return Results.Json(
                        new { error = $"Błąd sieciowy połączenia z bramką KSeF 2.0: {ex.Message}", code = "ksef.gateway_error" },
                        statusCode: StatusCodes.Status502BadGateway);
                }
                catch (TaskCanceledException) when (!ct.IsCancellationRequested)
                {
                    return Results.Json(
                        new { error = "Przekroczono czas odpowiedzi bramki KSeF 2.0 podczas sprawdzania statusu.", code = "ksef.gateway_timeout" },
                        statusCode: StatusCodes.Status504GatewayTimeout);
                }
            });

            api.MapGet("/invoices/{id:guid}/ksef-upo", [Authorize(Roles = "Owner,Employee,SuperAdmin")] async (
                Guid id,
                IDbContextFactory<ApplicationDbContext> dbFactory,
                SportRental.Admin.Services.Invoices.Ksef.IKsefSubmissionService ksefService,
                SportRental.Admin.Services.Logging.IAuditLogger auditLogger,
                ClaimsPrincipal user,
                CancellationToken ct) =>
            {
                var (callerTenant, callerIsSuperAdmin) = ResolveTenantContext(user);
                if (callerTenant == Guid.Empty && !callerIsSuperAdmin) return Results.Forbid();

                await using var db = await dbFactory.CreateDbContextAsync(ct);
                var inv = await db.Invoices.AsNoTracking().IgnoreQueryFilters().FirstOrDefaultAsync(i => i.Id == id, ct);
                if (inv is null) return Results.NotFound();
                if (!callerIsSuperAdmin && inv.TenantId != callerTenant) return Results.NotFound();

                var upo = await ksefService.GetStoredUpoAsync(id, inv.TenantId, ct);
                if (upo is null)
                {
                    return Results.NotFound(new { error = "Dokument UPO nie jest jeszcze dostępny dla tej faktury." });
                }

                Guid? actorId = Guid.TryParse(user.FindFirstValue(ClaimTypes.NameIdentifier), out var uid) ? uid : null;
                await auditLogger.LogTenantActionAsync(
                    tenantId: inv.TenantId,
                    action: "Ksef.UpoDownloaded",
                    entityType: "Invoice",
                    entityId: id,
                    message: $"Pobrano dokument UPO XML faktury {inv.Number} (KSeF: {inv.KsefNumber})",
                    actorUserId: actorId,
                    actorName: user.Identity?.Name,
                    cancellationToken: ct);

                return Results.File(upo.Value.XmlBytes, "application/xml; charset=utf-8", fileDownloadName: upo.Value.FileName);
            });

            // GET /api/invoices/export-csv — okresowy rejestr sprzedaży faktur VAT (CSV UTF-8 z BOM dla księgowości)
            api.MapGet("/invoices/export-csv", [Authorize(Roles = "Owner,Employee,SuperAdmin")] async (
                string? from,
                string? to,
                Guid? tenantId,
                SportRental.Admin.Services.Invoices.IKsefInvoiceExportService ksefExport,
                SportRental.Admin.Services.Logging.IAuditLogger auditLogger,
                ClaimsPrincipal user,
                CancellationToken ct) =>
            {
                var (callerTenant, callerIsSuperAdmin) = ResolveTenantContext(user);
                var targetTenant = callerIsSuperAdmin && tenantId is { } explicitTid && explicitTid != Guid.Empty
                    ? explicitTid
                    : callerTenant;
                if (targetTenant == Guid.Empty) return Results.Forbid();

                DateOnly? fromDate = null;
                if (!string.IsNullOrWhiteSpace(from))
                {
                    if (!DateOnly.TryParseExact(from.Trim(), "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var parsedFrom))
                        return Results.BadRequest(new { error = "Parametr 'from' musi mieć format RRRR-MM-DD." });
                    fromDate = parsedFrom;
                }

                DateOnly? toDate = null;
                if (!string.IsNullOrWhiteSpace(to))
                {
                    if (!DateOnly.TryParseExact(to.Trim(), "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var parsedTo))
                        return Results.BadRequest(new { error = "Parametr 'to' musi mieć format RRRR-MM-DD." });
                    toDate = parsedTo;
                }

                if (fromDate.HasValue && toDate.HasValue && fromDate.Value > toDate.Value)
                {
                    return Results.BadRequest(new { error = "Data początkowa nie może być późniejsza niż końcowa." });
                }

                var (csvBytes, fileName, rowCount) = await ksefExport.ExportInvoicesCsvAsync(targetTenant, fromDate, toDate, ct);
                Guid? actorId = Guid.TryParse(user.FindFirstValue(ClaimTypes.NameIdentifier), out var uid) ? uid : null;
                await auditLogger.LogTenantActionAsync(
                    tenantId: targetTenant,
                    action: "Invoice.ExportedAccountingCsv",
                    entityType: "Invoice",
                    entityId: null,
                    message: $"Wyeksportowano rejestr CSV faktur VAT ({rowCount} pozycji, zakres: {from ?? "*"}..{to ?? "*"})",
                    actorUserId: actorId,
                    actorName: user.Identity?.Name,
                    cancellationToken: ct);

                return Results.File(csvBytes, "text/csv; charset=utf-8", fileDownloadName: fileName);
            });

            // GET /api/calendar/ical/{token}.ics — podpisany, odwoływalny kanał subskrypcji iCalendar (RFC 5545)
            api.MapGet("/calendar/ical/{token}.ics", [AllowAnonymous] async (
                string token,
                HttpContext httpContext,
                SportRental.Admin.Services.Calendar.IIcalCalendarFeedService icalFeed,
                CancellationToken ct) =>
            {
                var rendered = await icalFeed.RenderFeedByTokenAsync(token, ct);
                if (rendered is null)
                {
                    return Results.NotFound();
                }

                httpContext.Response.Headers.CacheControl = "private, no-store, max-age=0";
                return Results.File(rendered.Value.IcsBytes, "text/calendar; charset=utf-8", fileDownloadName: rendered.Value.FileName);
            }).RequireRateLimiting("api");

            // Upload zdjęcia produktu
            api.MapPost("/products/{id:guid}/image", [Authorize(Roles = "Owner,SuperAdmin")] async (Guid id, HttpRequest request, IDbContextFactory<ApplicationDbContext> dbFactory, ImageVariantService images, IConfiguration config, ClaimsPrincipal user) =>
            {
                // SEC: ownership check — Owner może zmieniać zdjęcia tylko swojego tenanta;
                // SuperAdmin cross-tenant. Bez checka Owner z tenanta A mógł nadpisać zdjęcie produktu B.
                var (callerTenant, callerIsSuperAdmin) = ResolveTenantContext(user);
                if (callerTenant == Guid.Empty && !callerIsSuperAdmin) return Results.Forbid();

                await using var db = await dbFactory.CreateDbContextAsync();
                var product = await db.Products.IgnoreQueryFilters().FirstOrDefaultAsync(p => p.Id == id);
                if (product == null) return Results.NotFound();
                if (!callerIsSuperAdmin && product.TenantId != callerTenant)
                    return Results.NotFound();
                if (!request.HasFormContentType) return Results.BadRequest("Brak form-data");
                var form = await request.ReadFormAsync();
                var file = form.Files.FirstOrDefault();
                if (file == null || file.Length == 0) return Results.BadRequest("Brak pliku");
                var ext = Path.GetExtension(file.FileName).ToLowerInvariant();
                var allowed = new[] { ".jpg", ".jpeg", ".png", ".webp" };
                if (!allowed.Contains(ext)) return Results.BadRequest("Nieobsługiwane rozszerzenie pliku");
                var maxMb = config.GetValue<int?>("Storage:MaxUploadMB") ?? 5;
                if (file.Length > maxMb * 1024L * 1024L) return Results.BadRequest($"Plik jest zbyt duży. Maks: {maxMb} MB");
                await using var s = file.OpenReadStream();
                (string basePath, string defaultUrl, Dictionary<int, string> variants) saved;
                try
                {
                    saved = await images.SaveProductImageAsync(product.TenantId, product.Id, file.FileName, s);
                }
                catch (InvalidDataException ex)
                {
                    return Results.BadRequest(new { error = ex.Message });
                }
                product.ImageBasePath = saved.basePath;
                product.ImageUrl = saved.defaultUrl;
                product.ImageVariantWidths = saved.variants.Keys.OrderBy(width => width).ToArray();
                product.HasOriginalImage = true;
                db.Products.Update(product);
                await db.SaveChangesAsync();
                return Results.Ok(new
                {
                    imageUrl = product.ImageUrl,
                    basePath = product.ImageBasePath,
                    variants = saved.variants,
                    imageVariantWidths = product.ImageVariantWidths,
                    hasOriginalImage = product.HasOriginalImage
                });
            });

            // Upload logo tenanta
            api.MapPost("/tenants/{id:guid}/logo", [Authorize(Roles = "Owner,SuperAdmin")] async (Guid id, HttpRequest request, IDbContextFactory<ApplicationDbContext> dbFactory, ImageVariantService images, SportRental.Admin.Services.Cache.IAppCache appCache, IConfiguration config, ClaimsPrincipal user) =>
            {
                // SEC: ownership check — Owner może zmieniać logo TYLKO swojego tenanta.
                // Bez tego Owner z tenanta A mógł nadpisać logo tenanta B podając jego id.
                var (callerTenant, callerIsSuperAdmin) = ResolveTenantContext(user);
                if (callerTenant == Guid.Empty && !callerIsSuperAdmin) return Results.Forbid();
                if (!callerIsSuperAdmin && id != callerTenant) return Results.NotFound();

                await using var db = await dbFactory.CreateDbContextAsync();
                db.EnableSystemCrossTenantAccess();
                var tenant = await db.Tenants.FirstOrDefaultAsync(t => t.Id == id);
                if (tenant == null) return Results.NotFound();
                if (!request.HasFormContentType) return Results.BadRequest("Brak form-data");
                var form = await request.ReadFormAsync();
                var file = form.Files.FirstOrDefault();
                if (file == null || file.Length == 0) return Results.BadRequest("Brak pliku");
                var ext = Path.GetExtension(file.FileName).ToLowerInvariant();
                var allowed = new[] { ".jpg", ".jpeg", ".png", ".webp" };
                if (!allowed.Contains(ext)) return Results.BadRequest("Nieobsługiwane rozszerzenie pliku");
                var maxMb = config.GetValue<int?>("Storage:MaxUploadMB") ?? 5;
                if (file.Length > maxMb * 1024L * 1024L) return Results.BadRequest($"Plik jest zbyt duży. Maks: {maxMb} MB");
                await using var s = file.OpenReadStream();
                string url;
                try
                {
                    url = await images.SaveTenantLogoAsync(id, file.FileName, s);
                }
                catch (InvalidDataException ex)
                {
                    return Results.BadRequest(new { error = ex.Message });
                }
                tenant.LogoUrl = url;
                db.Tenants.Update(tenant);
                await db.SaveChangesAsync();
                appCache.InvalidateTenant(id);
                return Results.Ok(new { logoUrl = url });
            });

            // Anulowanie (usunięcie logiczne) wynajmu — deleguje do wspólnego IRentalLifecycleService
            // (Stripe refund poza blokadami DB, retry 40001, zwolnienie HowManyRented przy anulowaniu wydanego sprzętu).
            api.MapDelete("/rentals/{id:guid}", [Authorize(AuthenticationSchemes = ApiAuthSchemes)] async (
                Guid id,
                ClaimsPrincipal user,
                SportRental.Admin.Services.Rentals.IRentalLifecycleService lifecycle,
                CancellationToken ct) =>
            {
                var actorIdRaw = user.FindFirstValue(ClaimTypes.NameIdentifier);
                Guid? actorUserId = Guid.TryParse(actorIdRaw, out var parsedActor) ? parsedActor : null;

                var result = await lifecycle.CancelRentalAsync(
                    new SportRental.Admin.Services.Rentals.RentalCancelCommand(
                        RentalId: id,
                        CallerCustomerId: user.GetCustomerId(),
                        CallerIsStaff: user.IsAdmin(),
                        CallerIsSuperAdmin: user.IsInRole(RoleNames.SuperAdmin),
                        CallerStaffTenantId: user.GetTenantId() ?? Guid.Empty,
                        ActorUserId: actorUserId,
                        ActorName: user.Identity?.Name),
                    ct);

                if (!result.Succeeded)
                {
                    return result.ErrorKind switch
                    {
                        SportRental.Admin.Services.Rentals.RentalOperationErrorKind.NotFound => Results.NotFound(),
                        SportRental.Admin.Services.Rentals.RentalOperationErrorKind.PaymentGatewayFailure => Results.Json(
                            new { error = result.ErrorMessage ?? "Nie udało się zlecić zwrotu płatności. Wynajem nie został anulowany." },
                            statusCode: StatusCodes.Status502BadGateway),
                        _ => result.CurrentStatus.HasValue
                            ? Results.Conflict(new { error = result.ErrorMessage, status = result.CurrentStatus.Value.ToString() })
                            : Results.Conflict(new { error = result.ErrorMessage })
                    };
                }

                if (result.AlreadyProcessed)
                {
                    return Results.Ok(new { id, status = RentalStatus.Cancelled.ToString() });
                }

                return Results.Ok(new { id, status = RentalStatus.Cancelled.ToString(), refunded = result.Refunded });
            });

            // Lista wynajmów zalogowanego użytkownika/klienta (tenant scoped).
            // customer-id pobierane z tokena, nie z query — zapobiega IDOR (SEC-A03).
            api.MapGet("/my-rentals", [Authorize(AuthenticationSchemes = ApiAuthSchemes)] async (
                IDbContextFactory<ApplicationDbContext> dbFactory,
                IContractAccessLinkService contractLinks,
                System.Security.Claims.ClaimsPrincipal user,
                string? status,
                DateTime? from,
                DateTime? to) =>
            {
                var customerId = user.GetCustomerId();
                if (customerId is null)
                {
                    return Results.Forbid();
                }

                await using var db = await dbFactory.CreateDbContextAsync();
                var query = db.Rentals
                    .IgnoreQueryFilters()
                    .AsNoTracking()
                    .Include(r => r.Items)
                        .ThenInclude(i => i.Product)
                    .Include(r => r.Customer)
                    .Include(r => r.MarketplaceOrder)
                    .Where(r => r.CustomerId == customerId.Value);

                if (!string.IsNullOrWhiteSpace(status) && Enum.TryParse<RentalStatus>(status, true, out var st))
                {
                    query = query.Where(r => r.Status == st);
                }

                if (from.HasValue)
                {
                    query = query.Where(r => r.EndDateUtc >= from.Value);
                }
                if (to.HasValue)
                {
                    query = query.Where(r => r.StartDateUtc <= to.Value);
                }

                var nowUtc = DateTime.UtcNow;
                var list = await query
                    .AsNoTracking()
                    .OrderByDescending(r => r.StartDateUtc)
                    .Select(r => new SharedModels.MyRentalDto
                    {
                        Id = r.Id,
                        TenantId = r.TenantId,
                        MarketplaceOrderId = r.MarketplaceOrderId,
                        MarketplaceOrderNumber = r.MarketplaceOrder != null
                            ? r.MarketplaceOrder.OrderNumber
                            : null,
                        OrderSequence = r.OrderSequence,
                        OrderRentalCount = 1,
                        Title = r.Items.Count == 0
                            ? "Wynajem"
                            : (r.Items.Select(i => i.Product!.Name).FirstOrDefault() ?? "Wynajem") + (r.Items.Count > 1 ? $" (+{r.Items.Count - 1})" : string.Empty),
                        CustomerName = r.Customer != null ? r.Customer.FullName : string.Empty,
                        StartDateUtc = r.StartDateUtc,
                        EndDateUtc = r.EndDateUtc,
                        Quantity = r.Items.Sum(i => i.Quantity),
                        TotalAmount = r.TotalAmount,
                        DepositAmount = r.DepositAmount,
                        PaidAmount = r.PaidAmount,
                        DepositPaidAtUtc = r.DepositPaidAtUtc,
                        PaymentStatus = r.PaymentStatus,
                        Status = r.Status.ToString(),
                        CanCancel = (r.Status == RentalStatus.Pending || r.Status == RentalStatus.Confirmed) &&
                                    r.StartDateUtc > nowUtc &&
                                    (r.PaidAmount - (db.VoucherRedemptions.IgnoreQueryFilters()
                                        .Where(vr => vr.RentalId == r.Id)
                                        .Sum(vr => (decimal?)vr.Amount) ?? 0m)) <= 0m &&
                                    r.PaymentStatus != "Paid" &&
                                    r.PaymentStatus != "paid" &&
                                    r.PaymentStatus != "Succeeded" &&
                                    r.PaymentStatus != "succeeded" &&
                                    (r.DepositAmount <= 0m ||
                                     r.ReturnDepositRefund != null ||
                                     r.PaymentStatus == "DepositRefunded" ||
                                     r.PaymentStatus == "depositrefunded" ||
                                     (r.DepositPaidAtUtc == null &&
                                      r.PaymentStatus != "DepositPaid" &&
                                      r.PaymentStatus != "depositpaid") ||
                                     r.PaymentIntentId != null),
                        ContractUrl = r.ContractUrl,
                        RentalType = (SharedModels.RentalTypeDto)(int)r.RentalType,
                        HoursRented = r.HoursRented,
                        PaymentMethod = r.PaymentMethod,
                        PaidAtUtc = r.PaidAtUtc,
                        DamageCharge = r.DamageCharge,
                        IsSmsConfirmed = r.IsSmsConfirmed,
                        IssuedAtUtc = r.IssuedAtUtc,
                        ReturnedAtUtc = r.ReturnedAtUtc,
                        IssueNotes = r.IssueNotes,
                        ReturnNotes = r.ReturnNotes,
                        ReturnDepositRefund = r.ReturnDepositRefund,
                        Items = r.Items.Select(i => new SharedModels.MyRentalItemDto
                        {
                            RentalItemId = i.Id,
                            ProductId = i.ProductId,
                            ProductName = i.Product != null ? i.Product.Name : string.Empty,
                            Quantity = i.Quantity,
                            DailyPrice = i.PricePerDay,
                            HourlyPrice = i.PricePerHour,
                            TotalPrice = i.Subtotal
                        }).ToList()
                    })
                    .ToListAsync();

                if (list.Count > 0)
                {
                    var tenantIds = list.Select(r => r.TenantId).Distinct().ToList();
                    var rentalIds = list.Select(r => r.Id).ToList();
                    var orderIds = list
                        .Where(r => r.MarketplaceOrderId.HasValue)
                        .Select(r => r.MarketplaceOrderId!.Value)
                        .Distinct()
                        .ToList();

                    var tenantNames = await db.Tenants.IgnoreQueryFilters().AsNoTracking()
                        .Where(t => tenantIds.Contains(t.Id))
                        .ToDictionaryAsync(t => t.Id, t => t.Name);

                    var companyInfos = await db.CompanyInfos.IgnoreQueryFilters().AsNoTracking()
                        .Where(ci => tenantIds.Contains(ci.TenantId))
                        .GroupBy(ci => ci.TenantId)
                        .Select(g => g.First())
                        .ToDictionaryAsync(ci => ci.TenantId);

                    var reviewedIds = (await db.RentalReviews.IgnoreQueryFilters().AsNoTracking()
                            .Where(rv => rentalIds.Contains(rv.RentalId))
                            .Select(rv => rv.RentalId)
                            .Distinct()
                            .ToListAsync())
                        .ToHashSet();

                    var orderCounts = orderIds.Count == 0
                        ? new Dictionary<Guid, int>()
                        : await db.Rentals.IgnoreQueryFilters().AsNoTracking()
                            .Where(r => r.MarketplaceOrderId != null && orderIds.Contains(r.MarketplaceOrderId.Value))
                            .GroupBy(r => r.MarketplaceOrderId!.Value)
                            .ToDictionaryAsync(g => g.Key, g => g.Count());

                    var voucherRows = await db.VoucherRedemptions.IgnoreQueryFilters().AsNoTracking()
                        .Where(vr => rentalIds.Contains(vr.RentalId))
                        .Select(vr => new
                        {
                            vr.RentalId,
                            vr.Amount,
                            Code = vr.Voucher != null ? vr.Voucher.Code : null
                        })
                        .ToListAsync();

                    var voucherSums = voucherRows
                        .GroupBy(vr => vr.RentalId)
                        .ToDictionary(g => g.Key, g => g.Sum(vr => vr.Amount));

                    var voucherCodes = voucherRows
                        .GroupBy(vr => vr.RentalId)
                        .ToDictionary(
                            g => g.Key,
                            g => g.Select(x => x.Code).FirstOrDefault(c => !string.IsNullOrWhiteSpace(c)));

                    var discountRows = await db.DiscountRedemptions.IgnoreQueryFilters().AsNoTracking()
                        .Where(dr => rentalIds.Contains(dr.RentalId))
                        .Select(dr => new
                        {
                            dr.RentalId,
                            dr.AppliedAmount,
                            Code = dr.DiscountCode != null ? dr.DiscountCode.Code : null
                        })
                        .ToListAsync();

                    var discountSums = discountRows
                        .GroupBy(dr => dr.RentalId)
                        .ToDictionary(g => g.Key, g => g.Sum(dr => dr.AppliedAmount));

                    var discountCodes = discountRows
                        .GroupBy(dr => dr.RentalId)
                        .ToDictionary(
                            g => g.Key,
                            g => g.Select(x => x.Code).FirstOrDefault(c => !string.IsNullOrWhiteSpace(c)));

                    var unrefundableDepositIds = voucherSums.Count == 0
                        ? new HashSet<Guid>()
                        : (await db.Rentals.IgnoreQueryFilters().AsNoTracking()
                            .Where(r => voucherSums.Keys.Contains(r.Id) &&
                                        r.DepositAmount > 0m &&
                                        r.ReturnDepositRefund == null &&
                                        r.PaymentStatus != "DepositRefunded" &&
                                        r.PaymentStatus != "depositrefunded" &&
                                        (r.DepositPaidAtUtc != null || r.PaymentStatus == "DepositPaid" || r.PaymentStatus == "depositpaid") &&
                                        (r.PaymentIntentId == null || r.PaymentIntentId == string.Empty))
                            .Select(r => r.Id)
                            .ToListAsync())
                          .ToHashSet();

                    foreach (var rental in list)
                    {
                        if (rental.PaidAmount > 0m &&
                            voucherSums.TryGetValue(rental.Id, out var voucherRedeemed) &&
                            Math.Max(0m, rental.PaidAmount - voucherRedeemed) <= 0m &&
                            !unrefundableDepositIds.Contains(rental.Id) &&
                            (rental.Status == nameof(RentalStatus.Pending) || rental.Status == nameof(RentalStatus.Confirmed)) &&
                            rental.StartDateUtc > nowUtc &&
                            rental.PaymentStatus != "Paid" &&
                            rental.PaymentStatus != "paid" &&
                            rental.PaymentStatus != "Succeeded" &&
                            rental.PaymentStatus != "succeeded")
                        {
                            rental.CanCancel = true;
                        }

                        if (discountSums.TryGetValue(rental.Id, out var discSum) && discSum > 0m)
                        {
                            rental.DiscountAmount = discSum;
                            rental.AppliedDiscountCode = discountCodes.GetValueOrDefault(rental.Id);
                        }

                        if (voucherSums.TryGetValue(rental.Id, out var vouchSum) && vouchSum > 0m)
                        {
                            rental.VoucherAmount = vouchSum;
                            rental.AppliedVoucherCode = voucherCodes.GetValueOrDefault(rental.Id);
                        }

                        rental.TenantName = tenantNames.GetValueOrDefault(rental.TenantId) ?? string.Empty;
                        if (companyInfos.TryGetValue(rental.TenantId, out var ci))
                        {
                            rental.PickupAddress = ci.Address;
                            rental.PickupCity = ci.City;
                            rental.TenantPhoneNumber = ci.PhoneNumber;
                            rental.TenantEmail = ci.Email;
                            rental.OpeningHours = ci.OpeningHours;
                        }

                        rental.HasReview = reviewedIds.Contains(rental.Id);
                        if (rental.MarketplaceOrderId.HasValue &&
                            orderCounts.TryGetValue(rental.MarketplaceOrderId.Value, out var orderCount))
                        {
                            rental.OrderRentalCount = orderCount;
                        }

                        rental.PublicContractUrl = string.IsNullOrWhiteSpace(rental.ContractUrl)
                            ? null
                            : contractLinks.CreatePath(rental.Id);
                    }
                }

                return Results.Ok(list);
            });

            // Utworzenie krótkotrwałego holda na produkt.
            // Zalogowany: customer-id bierzemy z tokena; gość: generujemy serwerowy sessionId i zwracamy klientowi.
            // req.CustomerId jest ignorowane — poprzednio umożliwiało atakującemu podstawienie cudzego ID (SEC-A03).
            api.MapPost("/holds", [AllowAnonymous] async (
                SharedModels.CreateHoldRequest req,
                IDbContextFactory<ApplicationDbContext> dbFactory,
                ITenantProvider tenantProvider,
                IBusinessHoursService businessHours,
                System.Security.Claims.ClaimsPrincipal user) =>
            {
                if (req == null) return Results.BadRequest("Brak danych");
                if (req.Quantity <= 0) return Results.BadRequest("Ilość musi być > 0");
                if (req.StartDateUtc >= req.EndDateUtc) return Results.BadRequest("Zakres dat niepoprawny");
                var nowUtc = DateTime.UtcNow;
                if (!PolishRentalTime.IsStartSafelyInFuture(req.StartDateUtc, nowUtc))
                    return Results.BadRequest("Data rozpoczęcia musi być co najmniej 2 minuty w przyszłości");

                await using var db = await dbFactory.CreateDbContextAsync();

                var product = await db.Products.IgnoreQueryFilters()
                    .FirstOrDefaultAsync(p => p.Id == req.ProductId && p.IsActive && p.Available && !p.Disabled && !p.IsDeleted);
                if (product == null) return Results.NotFound("Nie znaleziono produktu");

                var isDemoTenant = await db.Tenants.IgnoreQueryFilters()
                    .Where(t => t.Id == product.TenantId)
                    .Select(t => (bool?)t.IsDemo)
                    .FirstOrDefaultAsync();
                if (isDemoTenant != false) return Results.NotFound("Nie znaleziono produktu");

                var tid = product.TenantId;

                var businessWindow = await businessHours.ValidateRentalWindowAsync(
                    tid,
                    req.StartDateUtc,
                    req.EndDateUtc);
                if (!businessWindow.IsValid)
                {
                    return Results.BadRequest(new
                    {
                        error = businessWindow.Reason ?? "Wypożyczalnia jest zamknięta w wybranym terminie."
                    });
                }

                var ttl = Math.Clamp(req.TtlMinutes ?? 10, 5, 30);

                var customerIdFromClaim = user.GetCustomerId();
                string? sessionId = null;
                if (customerIdFromClaim is null)
                {
                    // Guest path: accept client-provided sessionId only if it's long enough to resist guessing.
                    // Otherwise generate a cryptographically strong one server-side and return it.
                    sessionId = (!string.IsNullOrEmpty(req.SessionId) && req.SessionId.Length >= 24)
                        ? req.SessionId
                        : GenerateSessionId();
                }

                return await PostgresSerializationRetry.ExecuteConditionalAsync<IResult>(
                    dbFactory,
                    async (txDb, _, innerCt) =>
                    {
                        var txProduct = await txDb.Products.IgnoreQueryFilters()
                            .FirstOrDefaultAsync(p => p.Id == req.ProductId && p.IsActive && p.Available && !p.Disabled && !p.IsDeleted, innerCt);
                        if (txProduct == null)
                            return (Results.NotFound("Nie znaleziono produktu"), false);

                        var currentUtc = DateTime.UtcNow;
                        var overlappingReservedQty = await txDb.RentalItems
                            .IgnoreQueryFilters()
                            .Where(ri => ri.ProductId == req.ProductId)
                            .Join(txDb.Rentals.IgnoreQueryFilters().WhereInventoryBlocking(), ri => ri.RentalId, r => r.Id, (ri, r) => new { ri, r })
                            .Where(x => x.r.TenantId == tid
                                        && x.r.EndDateUtc > req.StartDateUtc
                                        && x.r.StartDateUtc < req.EndDateUtc)
                            .SumAsync(x => (int?)x.ri.Quantity, innerCt) ?? 0;

                        var activeHoldsQty = await txDb.ReservationHolds
                            .IgnoreQueryFilters()
                            .Where(h => h.ProductId == req.ProductId
                                        && h.TenantId == tid
                                        && h.ExpiresAtUtc > currentUtc
                                        && h.EndDateUtc > req.StartDateUtc
                                        && h.StartDateUtc < req.EndDateUtc)
                            .SumAsync(h => (int?)h.Quantity, innerCt) ?? 0;

                        if (overlappingReservedQty + activeHoldsQty + req.Quantity > txProduct.AvailableQuantity)
                        {
                            var conflict = Results.Conflict(new
                            {
                                message = $"Brak dostępności. Dostępne: {Math.Max(0, txProduct.AvailableQuantity - overlappingReservedQty - activeHoldsQty)}"
                            });
                            return (conflict, false);
                        }

                        var hold = new ReservationHold
                        {
                            Id = Guid.NewGuid(),
                            TenantId = tid,
                            ProductId = req.ProductId,
                            Quantity = req.Quantity,
                            StartDateUtc = req.StartDateUtc,
                            EndDateUtc = req.EndDateUtc,
                            CreatedAtUtc = currentUtc,
                            ExpiresAtUtc = currentUtc.AddMinutes(ttl),
                            CustomerId = customerIdFromClaim,
                            SessionId = sessionId
                        };

                        await txDb.ReservationHolds.AddAsync(hold, innerCt);
                        await txDb.SaveChangesAsync(innerCt);
                        return (Results.Created($"/api/holds/{hold.Id}", new { hold.Id, hold.ExpiresAtUtc, SessionId = sessionId }), true);
                    });
            });

            // Atomowe przedłużenie własnego holda. Nie tworzymy drugiego holda przed
            // usunięciem pierwszego, więc pełny stan magazynowy może być odświeżany.
            api.MapPost("/holds/{id:guid}/refresh", [AllowAnonymous] async (
                Guid id,
                string? sessionId,
                int? ttlMinutes,
                IDbContextFactory<ApplicationDbContext> dbFactory,
                ClaimsPrincipal user,
                CancellationToken ct) =>
            {
                return await PostgresSerializationRetry.ExecuteConditionalAsync<IResult>(
                    dbFactory,
                    async (txDb, _, innerCt) =>
                    {
                        var hold = await txDb.ReservationHolds.IgnoreQueryFilters()
                            .FirstOrDefaultAsync(h => h.Id == id, innerCt);
                        if (hold is null)
                            return (Results.NotFound(), false);

                        var customerId = user.GetCustomerId();
                        var ownedByCustomer = customerId.HasValue && hold.CustomerId == customerId.Value;
                        var ownedBySession = SessionIdEquals(hold.SessionId, sessionId);
                        var (staffTenantId, isSuperAdmin) = ResolveTenantContext(user);
                        var managedByStaff = user.IsAdmin() &&
                                             (isSuperAdmin || staffTenantId == hold.TenantId);
                        if (!managedByStaff && !ownedByCustomer && !ownedBySession)
                            return (Results.NotFound(), false);

                        var product = await txDb.Products.IgnoreQueryFilters()
                            .FirstOrDefaultAsync(p => p.Id == hold.ProductId && p.IsActive && p.Available && !p.Disabled && !p.IsDeleted, innerCt);
                        if (product is null)
                            return (Results.NotFound(), false);

                        var nowUtc = DateTime.UtcNow;
                        if (!PolishRentalTime.IsStartSafelyInFuture(hold.StartDateUtc, nowUtc))
                            return (Results.Conflict(new { error = "Termin wynajmu już się rozpoczął. Wybierz nowy termin." }), false);

                        var reservedQty = await txDb.RentalItems.IgnoreQueryFilters()
                            .Where(ri => ri.ProductId == hold.ProductId)
                            .Join(txDb.Rentals.IgnoreQueryFilters().WhereInventoryBlocking(), ri => ri.RentalId, r => r.Id, (ri, r) => new { ri, r })
                            .Where(x => x.r.TenantId == hold.TenantId &&
                                        x.r.EndDateUtc > hold.StartDateUtc &&
                                        x.r.StartDateUtc < hold.EndDateUtc)
                            .SumAsync(x => (int?)x.ri.Quantity, innerCt) ?? 0;
                        var otherHoldsQty = await txDb.ReservationHolds.IgnoreQueryFilters()
                            .Where(h => h.Id != hold.Id &&
                                        h.TenantId == hold.TenantId &&
                                        h.ProductId == hold.ProductId &&
                                        h.ExpiresAtUtc > nowUtc &&
                                        h.EndDateUtc > hold.StartDateUtc &&
                                        h.StartDateUtc < hold.EndDateUtc)
                            .SumAsync(h => (int?)h.Quantity, innerCt) ?? 0;

                        if (reservedQty + otherHoldsQty + hold.Quantity > product.AvailableQuantity)
                            return (Results.Conflict(new { error = "Wybrana ilość nie jest już dostępna." }), false);

                        hold.ExpiresAtUtc = nowUtc.AddMinutes(Math.Clamp(ttlMinutes ?? 10, 5, 30));
                        await txDb.SaveChangesAsync(innerCt);
                        return (Results.Ok(new { hold.Id, hold.ExpiresAtUtc, hold.SessionId }), true);
                    },
                    cancellationToken: ct);
            });

            // Usunięcie (zwolnienie) holda — ownership: customer-id z tokena LUB sessionId z query (SEC-A03).
            api.MapDelete("/holds/{id:guid}", [AllowAnonymous] async (
                Guid id,
                string? sessionId,
                IDbContextFactory<ApplicationDbContext> dbFactory,
                System.Security.Claims.ClaimsPrincipal user) =>
            {
                await using var db = await dbFactory.CreateDbContextAsync();
                var hold = await db.ReservationHolds.IgnoreQueryFilters().FirstOrDefaultAsync(h => h.Id == id);
                if (hold == null) return Results.NotFound();

                var customerIdFromClaim = user.GetCustomerId();
                var ownedByCustomer = customerIdFromClaim.HasValue && hold.CustomerId == customerIdFromClaim.Value;
                var ownedBySession = SessionIdEquals(hold.SessionId, sessionId);
                var (staffTenantId, isSuperAdmin) = ResolveTenantContext(user);
                var managedByStaff = user.IsAdmin() &&
                                     (isSuperAdmin || staffTenantId == hold.TenantId);

                if (!managedByStaff && !ownedByCustomer && !ownedBySession)
                {
                    return Results.NotFound();
                }

                db.ReservationHolds.Remove(hold);
                await db.SaveChangesAsync();
                return Results.Ok();
            });
        }
    }
}
