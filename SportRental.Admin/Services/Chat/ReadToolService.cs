using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SportRental.Admin.Services.Time;
using SportRental.Admin.Services.Guards;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;
using SportRental.Shared.Time;
using Ziarno.Polish;

namespace SportRental.Admin.Services.Chat;

/// <summary>
/// Read-only tools dla asystenta — pobiera dane domeny aplikacji żeby model mógł
/// odpowiedzieć konkretnymi liczbami zamiast halucynować. WSZYSTKO filtrowane po
/// TenantId z kontekstu — asystent nigdy nie widzi danych innego tenanta, nawet dla
/// SuperAdmin (ten musi przelogować się na właściwy tenant żeby widzieć jego dane).
/// </summary>
public sealed class ReadToolService
{
    private readonly IDbContextFactory<ApplicationDbContext> _dbFactory;
    private readonly ILogger<ReadToolService> _logger;

    public ReadToolService(
        IDbContextFactory<ApplicationDbContext> dbFactory,
        ILogger<ReadToolService> logger)
    {
        _dbFactory = dbFactory;
        _logger = logger;
    }

    /// <summary>
    /// Wynajmy do wydania dzisiaj (StartDate ≤ tomorrow) i do zwrotu dziś
    /// (EndDate ≤ tomorrow), tylko Active/Confirmed/Pending/Draft. Sortowane po EndDate.
    /// </summary>
    public async Task<string> GetTodayRentalsAsync(Guid tenantId, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        db.RequireTenant(tenantId);

        var nowUtc = DateTime.UtcNow;
        var todayLocal = PolishTimeZone.Today;
        var tomorrowEodUtc = PolishTimeZone.ToUtc(todayLocal.AddDays(2));

        var rentals = await db.Rentals
            .Include(r => r.Customer)
            .Include(r => r.Items)
            .Where(r => r.Status == RentalStatus.Active
                     || r.Status == RentalStatus.Confirmed
                     || r.Status == RentalStatus.Pending
                     || r.Status == RentalStatus.Draft)
            .Where(r => r.StartDateUtc <= tomorrowEodUtc && r.EndDateUtc >= nowUtc)
            .OrderBy(r => r.EndDateUtc)
            .Take(20)
            .Select(r => new
            {
                id = r.Id,
                customer = r.Customer != null ? r.Customer.FullName : "(nieznany)",
                customerEmail = r.Customer != null ? r.Customer.Email : null,
                status = r.Status.ToString(),
                startsAt = r.StartDateUtc,
                endsAt = r.EndDateUtc,
                itemsCount = r.Items.Count,
                totalAmount = r.TotalAmount
            })
            .ToListAsync(ct);

        return JsonSerializer.Serialize(new
        {
            asOf = nowUtc,
            count = rentals.Count,
            rentals
        });
    }

    /// <summary>
    /// Status produktu po SKU lub nazwie (case-insensitive contains). Pierwsze 5 trafień.
    /// Z terminem podaje też sztuki wolne przez cały okres i cenę za ten okres.
    /// </summary>
    public async Task<string> GetProductStatusAsync(
        Guid tenantId, string skuOrName, CancellationToken ct = default, string? pickup = null, string? returnAt = null)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        db.RequireTenant(tenantId);

        if (string.IsNullOrWhiteSpace(skuOrName))
            return JsonSerializer.Serialize(new { error = "skuOrName required" });

        RentalPeriod? period = null;
        if (!string.IsNullOrWhiteSpace(pickup) || !string.IsNullOrWhiteSpace(returnAt))
        {
            if (RentalPeriod.FromLocal(RentalPeriod.ParseInput(pickup?.Trim()), RentalPeriod.ParseInput(returnAt?.Trim())) is not RentalPeriod asked)
                return JsonSerializer.Serialize(new { error = "Podaj odbiór i późniejszy zwrot w formacie RRRR-MM-DDTGG:MM, czas polski." });
            if (asked.EndUtc <= DateTime.UtcNow)
                return JsonSerializer.Serialize(new { error = $"Ten termin już minął. W Polsce jest {RentalPeriod.Format(PolishRentalTime.FromUtc(DateTime.UtcNow))}." });
            period = asked;
        }

        var query = skuOrName.Trim().ToLowerInvariant();
        var name = PolishSearch.Pattern(skuOrName);
        var products = await CurrentInventory.Query(db, tenantId, DateTime.UtcNow)
            .Where(s => s.Product.Sku.ToLower().Contains(query) || EF.Functions.Like(PolishSearch.Plain(s.Product.Name), name, "\\"))
            .OrderBy(s => s.Product.Sku.ToLower() == query ? 0 : (s.Product.Sku.ToLower().StartsWith(query) ? 1 : 2))
            .ThenBy(s => s.Product.Id)
            .Take(5)
            .Select(s => new
            {
                id = s.Product.Id,
                sku = s.Product.Sku,
                name = s.Product.Name,
                available = s.Free > 0,
                availableQuantity = s.Free,
                totalQuantity = s.Product.AvailableQuantity,
                issuedQuantity = s.Issued,
                reservedQuantity = s.Reserved,
                dailyPrice = s.Product.DailyPrice,
                hourlyPrice = s.Product.HourlyPrice,
                category = s.Product.Category
            })
            .ToListAsync(ct);

        if (products.Count == 0)
            return JsonSerializer.Serialize(new { count = 0, message = "Brak produktów dla zapytania '" + skuOrName + "'" });

        var todayDate = DateOnly.FromDateTime(PolishTimeZone.Today);
        var productIds = products.Select(p => p.id).ToList();
        var activeRules = await db.PriceRules
            .AsNoTracking()
            .Where(r => productIds.Contains(r.ProductId) && r.IsActive && r.ToDate >= todayDate)
            .OrderByDescending(r => r.Priority)
            .ThenByDescending(r => r.CreatedAtUtc)
            .ThenBy(r => r.Id)
            .ToListAsync(ct);

        var stock = period is null ? null : await InventoryAvailability.ForTenantAsync(
            db, tenantId, [.. productIds], period.StartUtc, period.EndUtc, DateTime.UtcNow, ct);
        var closed = period is null ? null
            : (await ShopCalendar.LoadAsync(db, [tenantId], period.StartUtc, period.EndUtc, ct)).ClosedReason(tenantId, period.StartUtc, period.EndUtc);

        var enriched = new List<object>(products.Count);
        foreach (var p in products)
        {
            var inPeriod = period is null || stock is null ? null : new
            {
                freeUnits = stock.Free(p.id, p.totalQuantity),
                priceByDay = PriceCalculator.CalculateDailySubtotal(p.dailyPrice, 1, DateOnly.FromDateTime(period.PickupLocal), period.Days, activeRules.Where(r => r.ProductId == p.id)),
                priceByHour = period.Hours <= 24 && p.hourlyPrice is > 0m ? p.hourlyPrice * period.Hours : null
            };
            var todayRule = activeRules
                .FirstOrDefault(r => r.ProductId == p.id && r.FromDate <= todayDate && r.ToDate >= todayDate);
            var effectiveToday = PriceCalculator.ResolveDailyPrice(p.dailyPrice, todayRule);
            var rulesForProduct = activeRules
                .Where(r => r.ProductId == p.id)
                .Select(r => new
                {
                    name = r.Name,
                    fromDate = r.FromDate.ToString("yyyy-MM-dd"),
                    toDate = r.ToDate.ToString("yyyy-MM-dd"),
                    type = r.Type.ToString(),
                    value = r.Value,
                    priority = r.Priority
                })
                .ToList();

            enriched.Add(new
            {
                p.id,
                p.sku,
                p.name,
                p.available,
                p.availableQuantity,
                p.totalQuantity,
                p.issuedQuantity,
                p.reservedQuantity,
                p.dailyPrice,
                effectiveDailyPriceToday = effectiveToday,
                p.hourlyPrice,
                p.category,
                seasonalRules = rulesForProduct,
                inPeriod
            });
        }

        return JsonSerializer.Serialize(new
        {
            count = enriched.Count,
            period = period is null ? null : new { pickup = RentalPeriod.Format(period.PickupLocal), returnAt = RentalPeriod.Format(period.ReturnLocal), days = period.Days, hours = period.Hours, shopClosed = closed },
            products = enriched
        });
    }

    /// <summary>
    /// Trust info klienta — szuka po email (exact), znormalizowanym kluczu telefonu (<see cref="PolishNames.PhoneKey"/>)
    /// albo imieniu i nazwisku z obsługą polskiej odmiany (<see cref="PolishNames"/>).
    /// </summary>
    public async Task<string> GetCustomerTrustAsync(Guid tenantId, string emailOrPhoneOrName, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        db.RequireTenant(tenantId);

        if (string.IsNullOrWhiteSpace(emailOrPhoneOrName))
            return JsonSerializer.Serialize(new { error = "query required" });

        var trimmed = emailOrPhoneOrName.Trim();
        var plain = PolishSearch.Plain(trimmed);
        var plainPattern = PolishSearch.Pattern(trimmed);
        var escaped = EscapeLikePattern(trimmed);
        var pattern = $"%{escaped}%";
        var phoneKey = PolishNames.PhoneKey(trimmed);
        var terms = PolishNames.Terms(trimmed);
        var prefilter = PolishNames.Prefilter(terms);
        var prefilterPattern = !string.IsNullOrWhiteSpace(prefilter) && prefilter.All(static c => c < 128)
            ? $"%{EscapeLikePattern(prefilter)}%"
            : null;

        var candidates = await db.Customers
            .AsNoTracking()
            .Where(c => (c.Email != null && EF.Functions.ILike(c.Email, pattern, "\\"))
                || EF.Functions.Like(PolishSearch.Plain(c.FullName), plainPattern, "\\")
                || (prefilterPattern != null && EF.Functions.ILike(c.FullName, prefilterPattern, "\\"))
                || (c.PhoneNumber != null && EF.Functions.ILike(c.PhoneNumber, pattern, "\\")))
            .OrderBy(c => c.FullName)
            .Take(150)
            .Select(c => new
            {
                id = c.Id,
                fullName = c.FullName,
                email = c.Email,
                phone = c.PhoneNumber,
                trustLevel = c.TrustLevel.ToString(),
                completedRentals = c.TrustCompletedRentalsCount,
                averageScore = c.TrustAverageScore,
                incidentCount = c.TrustIncidentCount,
                hasManualOverride = c.TrustLevelManualOverride.HasValue,
                overrideReason = c.TrustLevelManualReason
            })
            .ToListAsync(ct);

        if (phoneKey.Length >= 7)
        {
            var tail3 = phoneKey[^3..];
            var phoneCandidates = await db.Customers
                .AsNoTracking()
                .Where(c => c.PhoneNumber != null)
                .OrderBy(c => c.PhoneNumber!.Contains(tail3) ? 0 : 1)
                .ThenBy(c => c.FullName)
                .Take(400)
                .Select(c => new
                {
                    id = c.Id,
                    fullName = c.FullName,
                    email = c.Email,
                    phone = c.PhoneNumber,
                    trustLevel = c.TrustLevel.ToString(),
                    completedRentals = c.TrustCompletedRentalsCount,
                    averageScore = c.TrustAverageScore,
                    incidentCount = c.TrustIncidentCount,
                    hasManualOverride = c.TrustLevelManualOverride.HasValue,
                    overrideReason = c.TrustLevelManualReason
                })
                .ToListAsync(ct);

            var existingIds = candidates.Select(c => c.id).ToHashSet();
            foreach (var pc in phoneCandidates)
            {
                if (existingIds.Add(pc.id))
                {
                    candidates.Add(pc);
                }
            }
        }

        if (candidates.Count == 0 && terms.Count > 0)
        {
            candidates = await db.Customers
                .AsNoTracking()
                .OrderBy(c => c.FullName)
                .Take(400)
                .Select(c => new
                {
                    id = c.Id,
                    fullName = c.FullName,
                    email = c.Email,
                    phone = c.PhoneNumber,
                    trustLevel = c.TrustLevel.ToString(),
                    completedRentals = c.TrustCompletedRentalsCount,
                    averageScore = c.TrustAverageScore,
                    incidentCount = c.TrustIncidentCount,
                    hasManualOverride = c.TrustLevelManualOverride.HasValue,
                    overrideReason = c.TrustLevelManualReason
                })
                .ToListAsync(ct);
        }

        var customers = candidates
            .Where(c =>
                (c.email != null && string.Equals(c.email, trimmed, StringComparison.OrdinalIgnoreCase)) ||
                (c.phone != null && (c.phone == trimmed || (phoneKey.Length >= 7 && PolishNames.PhoneKey(c.phone) == phoneKey))) ||
                PolishSearch.Plain(c.fullName).Contains(plain, StringComparison.Ordinal) ||
                (terms.Count > 0 && PolishNames.Matches(c.fullName, terms)))
            .Take(3)
            .ToList();

        if (customers.Count == 0)
            return JsonSerializer.Serialize(new { count = 0, message = "Brak klientów dla zapytania '" + emailOrPhoneOrName + "'" });

        return JsonSerializer.Serialize(new { count = customers.Count, customers });
    }

    /// <summary>
    /// Wyszukiwanie wynajmów: po fragmencie nazwy/email klienta, statusie i oknie czasowym.
    /// </summary>
    public async Task<string> SearchRentalsAsync(
        Guid tenantId,
        string? customerQuery,
        string? status,
        int? daysAhead,
        int? daysBehind,
        CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        db.RequireTenant(tenantId);

        var q = db.Rentals.Include(r => r.Customer).Include(r => r.Items).AsQueryable();

        if (!string.IsNullOrWhiteSpace(customerQuery))
        {
            var cqTrimmed = customerQuery.Trim();
            var cqPattern = $"%{EscapeLikePattern(cqTrimmed)}%";
            var cqPlain = PolishSearch.Pattern(cqTrimmed);
            var cqTerms = PolishNames.Terms(cqTrimmed);
            var cqPrefilter = PolishNames.Prefilter(cqTerms);
            var cqPrefilterPattern = !string.IsNullOrWhiteSpace(cqPrefilter) && cqPrefilter.All(static c => c < 128)
                ? $"%{EscapeLikePattern(cqPrefilter)}%"
                : null;

            q = q.Where(r => r.Customer != null &&
                (EF.Functions.Like(PolishSearch.Plain(r.Customer.FullName), cqPlain, "\\") ||
                 (cqPrefilterPattern != null && EF.Functions.ILike(r.Customer.FullName, cqPrefilterPattern, "\\")) ||
                 (r.Customer.Email != null && EF.Functions.ILike(r.Customer.Email, cqPattern, "\\")) ||
                 (r.Customer.PhoneNumber != null && EF.Functions.ILike(r.Customer.PhoneNumber, cqPattern, "\\"))));
        }

        if (!string.IsNullOrWhiteSpace(status))
        {
            if (Enum.TryParse<RentalStatus>(status, ignoreCase: true, out var st))
                q = q.Where(r => r.Status == st);
        }

        var nowUtc = DateTime.UtcNow;
        if (daysAhead.HasValue && daysAhead.Value > 0)
        {
            var threshold = nowUtc.AddDays(daysAhead.Value);
            q = q.Where(r => r.StartDateUtc <= threshold);
        }
        if (daysBehind.HasValue && daysBehind.Value > 0)
        {
            var threshold = nowUtc.AddDays(-daysBehind.Value);
            q = q.Where(r => r.EndDateUtc >= threshold);
        }

        var rentals = await q
            .OrderByDescending(r => r.StartDateUtc)
            .Take(15)
            .Select(r => new
            {
                id = r.Id,
                customer = r.Customer != null ? r.Customer.FullName : "(nieznany)",
                customerEmail = r.Customer != null ? r.Customer.Email : null,
                status = r.Status.ToString(),
                startsAt = r.StartDateUtc,
                endsAt = r.EndDateUtc,
                itemsCount = r.Items.Count,
                totalAmount = r.TotalAmount
            })
            .ToListAsync(ct);

        return JsonSerializer.Serialize(new { count = rentals.Count, rentals });
    }

    /// <summary>Wynajmy zaległe — EndDate &lt; teraz, status nie Completed/Cancelled.</summary>
    public async Task<string> GetOverdueRentalsAsync(Guid tenantId, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        db.RequireTenant(tenantId);

        var nowUtc = DateTime.UtcNow;
        var raw = await db.Rentals
            .Include(r => r.Customer)
            .Where(r => r.EndDateUtc < nowUtc
                     && r.Status != RentalStatus.Completed
                     && r.Status != RentalStatus.Cancelled)
            .OrderBy(r => r.EndDateUtc)
            .Take(20)
            .Select(r => new
            {
                id = r.Id,
                customer = r.Customer != null ? r.Customer.FullName : "(nieznany)",
                customerEmail = r.Customer != null ? r.Customer.Email : null,
                customerPhone = r.Customer != null ? r.Customer.PhoneNumber : null,
                status = r.Status.ToString(),
                endsAt = r.EndDateUtc,
                totalAmount = r.TotalAmount
            })
            .ToListAsync(ct);

        var rentals = raw.Select(r => new
        {
            r.id, r.customer, r.customerEmail, r.customerPhone, r.status, r.endsAt,
            daysOverdue = (int)(nowUtc - r.endsAt).TotalDays,
            r.totalAmount
        }).ToList();

        return JsonSerializer.Serialize(new { count = rentals.Count, rentals });
    }

    /// <summary>
    /// Co użytkownik powinien zrobić DZIŚ: do wydania (Confirmed/Active starting today),
    /// do zwrotu (kończące dziś), niepotwierdzone SMSy, draft do dokończenia.
    /// </summary>
    public async Task<string> GetPendingActionsAsync(Guid tenantId, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        db.RequireTenant(tenantId);

        var nowUtc = DateTime.UtcNow;
        var todayLocal = PolishTimeZone.Today;
        var todayStartUtc = PolishTimeZone.ToUtc(todayLocal);
        var tomorrowStartUtc = PolishTimeZone.ToUtc(todayLocal.AddDays(1));

        var stats = await db.Rentals
            .GroupBy(_ => 1)
            .Select(g => new
            {
                toIssueToday = g.Count(r => (r.Status == RentalStatus.Pending || r.Status == RentalStatus.Confirmed || r.Status == RentalStatus.Active)
                                          && r.StartDateUtc >= todayStartUtc && r.StartDateUtc < tomorrowStartUtc
                                          && r.IssuedAtUtc == null),
                toReturnToday = g.Count(r => (r.Status == RentalStatus.Active || r.Status == RentalStatus.Confirmed)
                                          && r.EndDateUtc >= todayStartUtc && r.EndDateUtc < tomorrowStartUtc),
                drafts = g.Count(r => r.Status == RentalStatus.Draft),
                pendingSmsConfirmation = g.Count(r => (r.Status == RentalStatus.Pending || r.Status == RentalStatus.Confirmed)
                                                   && r.IsSmsConfirmationSent && !r.IsSmsConfirmed),
                overdue = g.Count(r => r.EndDateUtc < nowUtc
                                    && r.Status != RentalStatus.Completed
                                    && r.Status != RentalStatus.Cancelled)
            })
            .SingleOrDefaultAsync(ct);

        return JsonSerializer.Serialize(stats ?? new
        {
            toIssueToday = 0, toReturnToday = 0, drafts = 0, pendingSmsConfirmation = 0, overdue = 0
        });
    }

    /// <summary>Przychody za period: today / week / month / year.</summary>
    public async Task<string> GetRevenueSummaryAsync(Guid tenantId, string? period, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        db.RequireTenant(tenantId);

        var todayLocal = PolishTimeZone.Today;
        var periodLower = (period ?? "month").Trim().ToLowerInvariant();
        var (label, since) = periodLower switch
        {
            "today" or "dzisiaj" => ("dzisiaj", PolishTimeZone.ToUtc(todayLocal)),
            "week" or "tydzien" or "tydzień" => ("tydzień", PolishTimeZone.ToUtc(todayLocal.AddDays(-7))),
            "year" or "rok" => ("rok", PolishTimeZone.ToUtc(todayLocal.AddDays(-365))),
            _ => ("miesiąc", PolishTimeZone.ToUtc(todayLocal.AddDays(-30)))
        };

        var goods = await db.SaleOrders
            .Where(o => o.CreatedAtUtc >= since && o.Status != SaleOrderStatus.Cancelled && o.Status != SaleOrderStatus.Refunded)
            .GroupBy(_ => 1)
            .Select(g => new { Count = g.Count(), Amount = g.Sum(o => o.TotalAmount) })
            .SingleOrDefaultAsync(ct);
        var goodsOrdersCount = goods?.Count ?? 0;
        var goodsAmount = goods?.Amount ?? 0m;

        var revenue = await db.Rentals
            .Where(r => r.CreatedAtUtc >= since
                     && r.Status != RentalStatus.Cancelled
                     && r.Status != RentalStatus.Draft)
            .GroupBy(_ => 1)
            .Select(g => new
            {
                period = label,
                since,
                rentalsCount = g.Count(),
                totalAmount = g.Sum(r => r.TotalAmount),
                completedCount = g.Count(r => r.Status == RentalStatus.Completed),
                completedAmount = g.Where(r => r.Status == RentalStatus.Completed).Sum(r => r.TotalAmount),
                averageAmount = g.Average(r => (decimal?)r.TotalAmount) ?? 0m,
                goodsOrdersCount,
                goodsAmount
            })
            .SingleOrDefaultAsync(ct);

        return JsonSerializer.Serialize(revenue ?? new
        {
            period = label,
            since,
            rentalsCount = 0,
            totalAmount = 0m,
            completedCount = 0,
            completedAmount = 0m,
            averageAmount = 0m,
            goodsOrdersCount,
            goodsAmount
        });
    }

    /// <summary>
    /// Pełna historia klienta — wszystkie wynajmy + trust info. Akceptuje email/phone/imię.
    /// </summary>
    public async Task<string> GetCustomerHistoryAsync(Guid tenantId, string emailOrPhoneOrName, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        db.RequireTenant(tenantId);

        if (string.IsNullOrWhiteSpace(emailOrPhoneOrName))
            return JsonSerializer.Serialize(new { error = "query required" });

        var trimmed = emailOrPhoneOrName.Trim();
        var qLower = trimmed.ToLowerInvariant();
        var plainName = PolishSearch.Pattern(trimmed);
        var phoneKey = PolishNames.PhoneKey(trimmed);
        var terms = PolishNames.Terms(trimmed);

        var customer = await db.Customers
            .Where(c =>
                (c.Email != null && c.Email.ToLower() == qLower) ||
                (c.PhoneNumber != null && c.PhoneNumber == trimmed) ||
                EF.Functions.Like(PolishSearch.Plain(c.FullName), plainName, "\\"))
            .FirstOrDefaultAsync(ct);

        if (customer is null)
        {
            var prefilter = PolishNames.Prefilter(terms);
            List<Customer> pool;
            if (phoneKey.Length >= 7)
            {
                var tail3 = phoneKey[^3..];
                pool = await db.Customers.AsNoTracking()
                    .Where(c => c.PhoneNumber != null)
                    .OrderBy(c => c.PhoneNumber!.Contains(tail3) ? 0 : 1)
                    .ThenBy(c => c.FullName)
                    .Take(400)
                    .ToListAsync(ct);
            }
            else if (!string.IsNullOrWhiteSpace(prefilter) && prefilter.All(static c => c < 128))
            {
                var safePre = $"%{EscapeLikePattern(prefilter)}%";
                pool = await db.Customers.AsNoTracking()
                    .Where(c => EF.Functions.ILike(c.FullName, safePre, "\\"))
                    .Take(150)
                    .ToListAsync(ct);
                if (pool.Count == 0)
                {
                    pool = await db.Customers.AsNoTracking().OrderBy(c => c.FullName).Take(400).ToListAsync(ct);
                }
            }
            else
            {
                pool = await db.Customers.AsNoTracking().OrderBy(c => c.FullName).Take(400).ToListAsync(ct);
            }

            customer = pool.FirstOrDefault(c =>
                (phoneKey.Length >= 7 && PolishNames.PhoneKey(c.PhoneNumber) == phoneKey) ||
                (terms.Count > 0 && PolishNames.Matches(c.FullName, terms)));
        }

        if (customer is null)
            return JsonSerializer.Serialize(new { found = false, query = emailOrPhoneOrName });

        var rentals = await db.Rentals
            .Where(r => r.CustomerId == customer.Id)
            .OrderByDescending(r => r.StartDateUtc)
            .Take(15)
            .Select(r => new
            {
                id = r.Id,
                status = r.Status.ToString(),
                startsAt = r.StartDateUtc,
                endsAt = r.EndDateUtc,
                totalAmount = r.TotalAmount
            })
            .ToListAsync(ct);

        return JsonSerializer.Serialize(new
        {
            found = true,
            customer = new
            {
                id = customer.Id,
                fullName = customer.FullName,
                email = customer.Email,
                phone = customer.PhoneNumber,
                trustLevel = customer.TrustLevel.ToString(),
                completedRentals = customer.TrustCompletedRentalsCount,
                averageScore = customer.TrustAverageScore,
                incidentCount = customer.TrustIncidentCount
            },
            rentalsCount = rentals.Count,
            rentals
        });
    }

    /// <summary>
    /// Najlepsi klienci według liczby wynajmów albo łącznej wartości. Max N (default 10).
    /// </summary>
    public async Task<string> GetTopCustomersAsync(Guid tenantId, string? by, int limit, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        db.RequireTenant(tenantId);

        var byLower = (by ?? "rentals").Trim().ToLowerInvariant();
        var actualLimit = Math.Clamp(limit <= 0 ? 10 : limit, 1, 50);

        var query = db.Rentals
            .Where(r => r.Status != RentalStatus.Cancelled && r.Status != RentalStatus.Draft)
            .GroupBy(r => r.CustomerId)
            .Select(g => new
            {
                customerId = g.Key,
                rentalsCount = g.Count(),
                totalAmount = g.Sum(r => r.TotalAmount),
                lastRentalAt = g.Max(r => r.StartDateUtc)
            });

        query = byLower switch
        {
            "revenue" or "amount" or "wartosc" or "wartość" => query.OrderByDescending(x => x.totalAmount),
            _ => query.OrderByDescending(x => x.rentalsCount)
        };

        var topAggregates = await query.Take(actualLimit).ToListAsync(ct);
        if (topAggregates.Count == 0)
            return JsonSerializer.Serialize(new { count = 0, by = byLower, customers = Array.Empty<object>() });

        var customerIds = topAggregates.Select(x => x.customerId).ToList();
        var customers = await db.Customers
            .Where(c => customerIds.Contains(c.Id))
            .Select(c => new { c.Id, c.FullName, c.Email, c.PhoneNumber, c.TrustLevel })
            .ToListAsync(ct);

        var result = topAggregates
            .Select(t => new
            {
                t.customerId,
                customer = customers.FirstOrDefault(c => c.Id == t.customerId)?.FullName ?? "(nieznany)",
                email = customers.FirstOrDefault(c => c.Id == t.customerId)?.Email,
                phone = customers.FirstOrDefault(c => c.Id == t.customerId)?.PhoneNumber,
                trustLevel = customers.FirstOrDefault(c => c.Id == t.customerId)?.TrustLevel.ToString(),
                rentalsCount = t.rentalsCount,
                totalAmount = t.totalAmount,
                lastRentalAt = t.lastRentalAt
            })
            .ToList();

        return JsonSerializer.Serialize(new { count = result.Count, by = byLower, customers = result });
    }

    /// <summary>Sprzęt wypożyczany najczęściej w ostatnich <paramref name="days"/> dniach.</summary>
    public async Task<string> GetTopProductsAsync(Guid tenantId, int days, int limit, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        db.RequireTenant(tenantId);

        var window = Math.Clamp(days <= 0 ? 30 : days, 1, 365);
        var now = DateTime.UtcNow;
        var since = now.AddDays(-window);
        var products = await db.RentalItems
            .Where(i => i.Rental!.StartDateUtc >= since && i.Rental.StartDateUtc <= now &&
                i.Rental.Status != RentalStatus.Cancelled && i.Rental.Status != RentalStatus.Draft)
            .GroupBy(i => new { i.ProductId, i.Product!.Name, i.Product.Sku })
            .Select(g => new { name = g.Key.Name, sku = g.Key.Sku, rentedPieces = g.Sum(i => i.Quantity), rentalsCount = g.Count() })
            .OrderByDescending(p => p.rentedPieces).ThenBy(p => p.name)
            .Take(Math.Clamp(limit <= 0 ? 10 : limit, 1, 30))
            .ToListAsync(ct);
        return JsonSerializer.Serialize(new { windowDays = window, count = products.Count, products });
    }

    /// <summary>Lista pracowników wypożyczalni (wraz z rolą).</summary>
    public async Task<string> GetEmployeeListAsync(Guid tenantId, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        db.RequireTenant(tenantId);

        var employees = await db.Employees
            .Where(e => !e.IsDeleted)
            .OrderBy(e => e.FullName)
            .Select(e => new
            {
                id = e.Id,
                fullName = e.FullName,
                email = e.Email,
                phone = e.Telephone,
                role = e.Role.ToString(),
                position = e.Position,
                city = e.City
            })
            .ToListAsync(ct);

        var pendingInvitations = await db.EmployeeInvitations
            .IgnoreQueryFilters()
            .Where(i => i.TenantId == tenantId && !i.IsUsed && i.ExpiresAtUtc > DateTime.UtcNow)
            .Select(i => new { i.Email, role = i.Role.ToString(), expiresAt = i.ExpiresAtUtc })
            .ToListAsync(ct);

        return JsonSerializer.Serialize(new
        {
            employeesCount = employees.Count,
            pendingInvitationsCount = pendingInvitations.Count,
            employees,
            pendingInvitations
        });
    }

    /// <summary>
    /// Forecast prosty — porównuje liczbę wynajmów ostatnich 30 dni vs poprzednich 30 dni
    /// i wyciąga linear extrapolation na następne 30 dni. Opcjonalnie filter po nazwie produktu.
    /// </summary>
    public async Task<string> ForecastDemandAsync(Guid tenantId, string? productQuery, int days, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        db.RequireTenant(tenantId);

        var window = days <= 0 ? 30 : Math.Min(days, 90);
        var now = DateTime.UtcNow;
        var sinceA = now.AddDays(-window);
        var sinceB = now.AddDays(-window * 2);

        var baseQuery = db.Rentals
            .Where(r => r.Status != RentalStatus.Cancelled && r.Status != RentalStatus.Draft);

        if (!string.IsNullOrWhiteSpace(productQuery))
        {
            var q = productQuery.Trim().ToLowerInvariant();
            var name = PolishSearch.Pattern(productQuery);
            baseQuery = baseQuery.Where(r => r.Items.Any(i =>
                db.Products.Any(p => p.Id == i.ProductId
                    && (EF.Functions.Like(PolishSearch.Plain(p.Name), name, "\\") || p.Sku.ToLower().Contains(q)))));
        }

        var recent = await baseQuery.Where(r => r.StartDateUtc >= sinceA).CountAsync(ct);
        var previous = await baseQuery.Where(r => r.StartDateUtc >= sinceB && r.StartDateUtc < sinceA).CountAsync(ct);

        var trendPct = previous == 0 ? (recent > 0 ? 100.0 : 0.0)
                                     : Math.Round((recent - previous) * 100.0 / previous, 1);
        var projection = previous == 0 ? recent : (int)Math.Round(recent * (1 + trendPct / 100.0));

        return JsonSerializer.Serialize(new
        {
            windowDays = window,
            productFilter = productQuery,
            rentalsLastWindow = recent,
            rentalsPreviousWindow = previous,
            trendPct,
            projectedNextWindow = projection,
            interpretation = trendPct >= 25 ? "rosnące zainteresowanie"
                : trendPct <= -25 ? "spadek zainteresowania"
                : "stabilnie"
        });
    }

    /// <summary>Znajdź wynajem powiązany z konkretnym sprzętem (po SKU produktu).</summary>
    public async Task<string> FindRentalBySkuAsync(Guid tenantId, string sku, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        db.RequireTenant(tenantId);

        if (string.IsNullOrWhiteSpace(sku))
            return JsonSerializer.Serialize(new { error = "sku required" });

        var product = await db.Products.FirstOrDefaultAsync(
            p => p.Sku.ToLower() == sku.Trim().ToLowerInvariant(), ct);
        if (product is null)
            return JsonSerializer.Serialize(new { found = false, message = "Brak produktu o SKU '" + sku + "'" });

        var rentals = await db.RentalItems
            .Include(ri => ri.Rental).ThenInclude(r => r!.Customer)
            .Where(ri => ri.ProductId == product.Id
                     && ri.Rental != null
                     && ri.Rental.Status != RentalStatus.Completed
                     && ri.Rental.Status != RentalStatus.Cancelled)
            .OrderByDescending(ri => ri.Rental!.StartDateUtc)
            .Take(5)
            .Select(ri => new
            {
                rentalId = ri.RentalId,
                customer = ri.Rental!.Customer != null ? ri.Rental.Customer.FullName : "(nieznany)",
                customerPhone = ri.Rental.Customer != null ? ri.Rental.Customer.PhoneNumber : null,
                status = ri.Rental.Status.ToString(),
                startsAt = ri.Rental.StartDateUtc,
                endsAt = ri.Rental.EndDateUtc,
                quantity = ri.Quantity
            })
            .ToListAsync(ct);

        return JsonSerializer.Serialize(new
        {
            found = true,
            product = new { id = product.Id, sku = product.Sku, name = product.Name },
            activeRentalsCount = rentals.Count,
            activeRentals = rentals
        });
    }

    /// <summary>
    /// Liczba aktywnych wynajmów + krótki breakdown.
    /// </summary>
    public async Task<string> CountActiveRentalsAsync(Guid tenantId, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        db.RequireTenant(tenantId);

        var nowUtc = DateTime.UtcNow;
        var todayLocal = PolishTimeZone.Today;
        var todayStartUtc = PolishTimeZone.ToUtc(todayLocal);
        var tomorrowUtc = PolishTimeZone.ToUtc(todayLocal.AddDays(1));
        var weekAheadUtc = PolishTimeZone.ToUtc(todayLocal.AddDays(7));

        var stats = await db.Rentals
            .GroupBy(_ => 1)
            .Select(g => new
            {
                active = g.Count(r => r.Status == RentalStatus.Active || r.Status == RentalStatus.Confirmed),
                draft = g.Count(r => r.Status == RentalStatus.Draft),
                completed = g.Count(r => r.Status == RentalStatus.Completed),
                cancelled = g.Count(r => r.Status == RentalStatus.Cancelled),
                endingToday = g.Count(r => r.EndDateUtc >= nowUtc && r.EndDateUtc < tomorrowUtc
                                        && (r.Status == RentalStatus.Active || r.Status == RentalStatus.Confirmed)),
                startingToday = g.Count(r => r.StartDateUtc >= todayStartUtc && r.StartDateUtc < tomorrowUtc),
                upcomingThisWeek = g.Count(r => r.StartDateUtc >= tomorrowUtc && r.StartDateUtc < weekAheadUtc)
            })
            .SingleOrDefaultAsync(ct);

        return JsonSerializer.Serialize(stats ?? new
        {
            active = 0, draft = 0, completed = 0, cancelled = 0,
            endingToday = 0, startingToday = 0, upcomingThisWeek = 0
        });
    }

    internal static string EscapeLikePattern(string input) =>
        input
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("%", "\\%", StringComparison.Ordinal)
            .Replace("_", "\\_", StringComparison.Ordinal);
}
