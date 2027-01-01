using System.Data;
using Microsoft.EntityFrameworkCore;
using SportRental.Admin.Services.Contracts;
using SportRental.Admin.Services.Guards;
using SportRental.Admin.Services.Search;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;
using SportRental.Shared.Models;
using SportRental.Shared.Time;

namespace SportRental.Admin.Services.Rentals;

/// <summary>One customer's bookings can span multiple shops. Start every query with that customer.</summary>
internal sealed class CustomerRentalHistory(
    ApplicationDbContext db, Guid customerId, IContractAccessLinkService contracts, DateTime nowUtc)
{
    private IQueryable<Rental> Mine => db.Rentals.IgnoreQueryFilters().AsNoTracking()
        .Where(r => r.CustomerId == customerId && customerId != Guid.Empty);

    internal async Task<List<MyRentalDto>> ReadAsync(
        string? status, DateTime? from, DateTime? to, Guid? orderId, Guid[]? ids, CancellationToken ct)
    {
        var query = Mine;
        if (orderId is { } order)
            query = query.Where(r => r.MarketplaceOrderId == order);
        if (ids is not null)
            query = query.Where(r => ids.Contains(r.Id));
        if (Enum.TryParse<RentalStatus>(status, true, out var state))
            query = query.Where(r => r.Status == state);
        if (from is { } start)
            query = query.Where(r => r.EndDateUtc >= PolishRentalTime.NormalizeUtc(start));
        if (to is { } end)
            query = query.Where(r => r.StartDateUtc <= PolishRentalTime.NormalizeUtc(end));
        var rows = await ReadRowsAsync(query, ct);
        if (orderId.HasValue)
            rows = [.. rows.OrderBy(r => r.OrderSequence ?? int.MaxValue).ThenBy(r => r.Id)];
        return rows;
    }

    internal async Task<RentalHistoryPage> PageAsync(RentalHistoryRequest request, CancellationToken ct)
    {
        // Keep counts, selected order keys and item prices on a single snapshot.
        await using var snapshot = db.Database.IsRelational()
            ? await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct) : null;
        var status = request.Status;
        var matches = Search(request.Search).Select(r => new
        {
            r.Id,
            Order = r.MarketplaceOrderId ?? r.Id,
            r.StartDateUtc,
            State = r.Status == RentalStatus.Cancelled ? "cancelled" :
                r.Status == RentalStatus.Completed || r.ReturnedAtUtc != null ? "completed" : "active",
            Next = r.Status == RentalStatus.Active || r.IssuedAtUtc != null ? r.EndDateUtc : r.StartDateUtc
        });

        // Count matching lines for the chips and distinct visible orders for the pager together.
        var summary = await matches.GroupBy(_ => 1).Select(g => new
        {
            Active = g.Count(r => r.State == "active"),
            Completed = g.Count(r => r.State == "completed"),
            Cancelled = g.Count(r => r.State == "cancelled"),
            Orders = g.Where(r => status == "all" || r.State == status)
                .Select(r => r.Order).Distinct().Count()
        }).SingleOrDefaultAsync(ct);
        var counts = summary is null ? new RentalHistoryCounts(0, 0, 0)
            : new RentalHistoryCounts(summary.Active, summary.Completed, summary.Cancelled);
        var orders = summary?.Orders ?? 0;
        if (orders == 0)
            return new RentalHistoryPage([], counts, 1, 0);

        // A checkout's matching rentals stay on the same page. Only fetch the
        // selected booking ids in the third query, without repeating text search.
        var page = Math.Clamp(request.Page, 1, RentalHistoryPage.PageCount(orders));
        var selected = await matches.Where(r => status == "all" || r.State == status)
            .GroupBy(r => r.Order)
            .Select(g => new
            {
                Id = g.Key,
                Next = g.Min(r => r.State == "active" ? (DateTime?)r.Next : null),
                Latest = g.Max(r => r.StartDateUtc),
                RentalIds = EF.Functions.ArrayAgg(g.Select(r => r.Id))
            })
            .OrderBy(g => g.Next == null)
            .ThenBy(g => g.Next).ThenByDescending(g => g.Latest).ThenBy(g => g.Id)
            .Skip((page - 1) * RentalHistoryRequest.PageSize).Take(RentalHistoryRequest.PageSize)
            .ToListAsync(ct);
        var ids = selected.SelectMany(g => g.RentalIds ?? []).ToArray();
        var rows = await ReadRowsAsync(Mine.Where(r => ids.Contains(r.Id)), ct);
        if (snapshot is not null)
            await snapshot.CommitAsync(ct);

        var positions = selected.Select((order, index) => (order.Id, index)).ToDictionary(p => p.Id, p => p.index);
        return new RentalHistoryPage([.. rows.OrderBy(r => positions[r.MarketplaceOrderId ?? r.Id])
            .ThenBy(r => r.OrderSequence ?? int.MaxValue).ThenBy(r => r.Id)], counts, page, orders);
    }

    private IQueryable<Rental> Search(string search)
    {
        if (search.Length == 0)
            return Mine;

        var code = search.TrimStart('#').Trim();
        if (Guid.TryParse(code, out var id))
            return Mine.Where(r => r.Id == id || r.MarketplaceOrderId == id);

        var pattern = PolishSearch.Pattern(search);
        var orderPattern = code.Length == 0 ? pattern : $"%{SearchService.EscapeLikePattern(code)}%";
        var prefix = code is { Length: > 0 and <= 8 } && code.All(char.IsAsciiHexDigit)
            ? code.ToLowerInvariant() : null;
        return Mine.Where(r =>
            (prefix != null && r.Id.ToString().StartsWith(prefix)) ||
            (r.MarketplaceOrder != null && r.MarketplaceOrder.CustomerId == customerId &&
                EF.Functions.ILike(r.MarketplaceOrder.OrderNumber, orderPattern, "\\")) ||
            db.Tenants.Any(t => t.Id == r.TenantId && EF.Functions.Like(PolishSearch.Plain(t.Name), pattern, "\\")) ||
            db.CompanyInfos.IgnoreQueryFilters().Any(c => c.TenantId == r.TenantId &&
                ((c.City != null && EF.Functions.Like(PolishSearch.Plain(c.City), pattern, "\\")) ||
                 (c.Address != null && EF.Functions.Like(PolishSearch.Plain(c.Address), pattern, "\\")))) ||
            r.Items.Any(i => i.Product != null && i.Product.TenantId == r.TenantId &&
                EF.Functions.Like(PolishSearch.Plain(i.Product.Name), pattern, "\\")));
    }

    private async Task<List<MyRentalDto>> ReadRowsAsync(IQueryable<Rental> rentals, CancellationToken ct)
    {
        var reviews = db.RentalReviews.IgnoreQueryFilters().Where(v => v.CustomerId == customerId);
        var vouchers = db.VoucherRedemptions.IgnoreQueryFilters();
        var discounts = db.DiscountRedemptions.IgnoreQueryFilters();
        var mine = Mine;
        // Project only the fields needed by the receipt, payment and cancellation
        // rules. In particular, do not fetch the terms snapshot for every row.
        var rows = await rentals
            .LeftJoin(db.Tenants, r => r.TenantId, t => t.Id, (r, t) => new { Booking = r, Shop = t })
            .LeftJoin(db.CompanyInfos.IgnoreQueryFilters(), row => row.Booking.TenantId, c => c.TenantId,
                (row, info) => new { row.Booking, row.Shop, Info = info })
            .OrderByDescending(row => row.Booking.StartDateUtc).ThenBy(row => row.Booking.Id)
            .Select(row => new
            {
                Row = new Rental
                {
                    Id = row.Booking.Id,
                    TenantId = row.Booking.TenantId,
                    StartDateUtc = row.Booking.StartDateUtc,
                    EndDateUtc = row.Booking.EndDateUtc,
                    Status = row.Booking.Status,
                    TotalAmount = row.Booking.TotalAmount,
                    DepositAmount = row.Booking.DepositAmount,
                    PaidAmount = row.Booking.PaidAmount,
                    PaymentStatus = row.Booking.PaymentStatus,
                    PaymentIntentId = row.Booking.PaymentIntentId,
                    PendingRefund = row.Booking.PendingRefund,
                    DepositPaidAtUtc = row.Booking.DepositPaidAtUtc,
                    PaidAtUtc = row.Booking.PaidAtUtc,
                    DamageCharge = row.Booking.DamageCharge,
                    DepositAppliedToDamage = row.Booking.DepositAppliedToDamage,
                    DamagePaidAmount = row.Booking.DamagePaidAmount,
                    DamagePaidAtUtc = row.Booking.DamagePaidAtUtc,
                    ReturnDepositRefund = row.Booking.ReturnDepositRefund,
                    IssuedAtUtc = row.Booking.IssuedAtUtc,
                    ReturnedAtUtc = row.Booking.ReturnedAtUtc
                },
                View = new MyRentalDto
                {
                    TenantName = row.Info != null && row.Info.Name != null && row.Info.Name.Trim() != "" ? row.Info.Name.Trim() : row.Shop == null ? "" : row.Shop.Name,
                    PickupAddress = row.Info == null ? null : row.Info.Address,
                    PickupCity = row.Info == null ? null : row.Info.City,
                    TenantPhoneNumber = row.Info == null ? null : row.Info.PhoneNumber,
                    TenantEmail = row.Info == null ? null : row.Info.Email,
                    OpeningHours = row.Info == null ? null : row.Info.OpeningHours,
                    CustomerName = row.Booking.Customer == null ? "" : row.Booking.Customer.FullName,
                    OrderSequence = row.Booking.OrderSequence,
                    MarketplaceOrderId = row.Booking.MarketplaceOrderId,
                    MarketplaceOrderNumber = row.Booking.MarketplaceOrder != null &&
                        row.Booking.MarketplaceOrder.CustomerId == customerId ? row.Booking.MarketplaceOrder.OrderNumber : null,
                    OrderRentalCount = row.Booking.MarketplaceOrderId == null ? 1 :
                        mine.Count(other => other.MarketplaceOrderId == row.Booking.MarketplaceOrderId),
                    ContractUrl = row.Booking.ContractUrl,
                    RentalType = (RentalTypeDto)(int)row.Booking.RentalType,
                    HoursRented = row.Booking.HoursRented,
                    PaymentMethod = row.Booking.PaymentMethod,
                    IsSmsConfirmed = row.Booking.IsSmsConfirmed,
                    IssueNotes = row.Booking.IssueNotes,
                    ReturnNotes = row.Booking.ReturnNotes,
                    HasReview = reviews.Any(v => v.RentalId == row.Booking.Id && v.TenantId == row.Booking.TenantId),
                    VoucherAmount = vouchers.Where(v => v.RentalId == row.Booking.Id && v.TenantId == row.Booking.TenantId)
                        .Sum(v => v.Amount),
                    AppliedVoucherCode = vouchers.Where(v => v.RentalId == row.Booking.Id && v.TenantId == row.Booking.TenantId &&
                        v.Voucher != null && v.Voucher.TenantId == v.TenantId)
                        .OrderBy(v => v.RedeemedAtUtc).ThenBy(v => v.Id).Select(v => v.Voucher!.Code).FirstOrDefault(),
                    DiscountAmount = discounts.Where(d => d.RentalId == row.Booking.Id && d.TenantId == row.Booking.TenantId)
                        .Sum(d => d.AppliedAmount),
                    AppliedDiscountCode = discounts.Where(d => d.RentalId == row.Booking.Id && d.TenantId == row.Booking.TenantId &&
                        d.DiscountCode != null && d.DiscountCode.TenantId == d.TenantId)
                        .OrderBy(d => d.RedeemedAtUtc).ThenBy(d => d.Id).Select(d => d.DiscountCode!.Code).FirstOrDefault(),
                    Items = row.Booking.Items.OrderBy(i => i.Id).Select(i => new MyRentalItemDto
                    {
                        RentalItemId = i.Id,
                        ProductId = i.ProductId,
                        ProductName = i.Product != null && i.Product.TenantId == row.Booking.TenantId ? i.Product.Name : "",
                        CanBookAgain = row.Shop != null && !row.Shop.IsDemo && i.Product != null &&
                            i.Product.TenantId == row.Booking.TenantId && i.Product.IsActive && !i.Product.Disabled &&
                            !i.Product.IsDeleted && i.Product.Available && i.Product.AvailableQuantity > 0,
                        Quantity = i.Quantity,
                        DailyPrice = i.PricePerDay,
                        HourlyPrice = i.PricePerHour,
                        TotalPrice = i.Subtotal
                    }).ToList()
                }
            }).ToListAsync(ct);

        List<MyRentalDto> result = new(rows.Count);
        foreach (var row in rows)
        {
            var rental = row.Row;
            var dto = row.View;
            dto.Id = rental.Id;
            dto.TenantId = rental.TenantId;
            dto.StartDateUtc = rental.StartDateUtc;
            dto.EndDateUtc = rental.EndDateUtc;
            dto.Status = rental.Status.ToString();
            dto.Title = dto.Items.FirstOrDefault(i => !string.IsNullOrWhiteSpace(i.ProductName))?.ProductName ?? "Wynajem";
            if (dto.Items.Count > 1)
                dto.Title += $" (+{dto.Items.Count - 1})";
            dto.Quantity = dto.Items.Sum(i => i.Quantity);
            dto.TotalAmount = rental.TotalAmount;
            dto.DepositAmount = rental.DepositAmount;
            dto.PaidAmount = rental.PaidAmount;
            dto.PaymentStatus = rental.PaymentStatus;
            dto.PaidAtUtc = rental.PaidAtUtc;
            dto.DepositPaidAtUtc = rental.DepositPaidAtUtc;
            dto.DamageCharge = rental.DamageCharge;
            dto.DamagePaidAmount = rental.DamagePaidAmount;
            dto.DamagePaidAtUtc = rental.DamagePaidAtUtc;
            dto.DepositAppliedToDamage = rental.DamageCharge > 0m ? RentalCredit.DamageCoveredByDeposit(rental) : null;
            dto.ReturnDepositRefund = rental.ReturnDepositRefund;
            dto.IssuedAtUtc = rental.IssuedAtUtc;
            dto.ReturnedAtUtc = rental.ReturnedAtUtc;
            dto.CreditedAmount = RentalGuards.GetPaidAmount(rental);
            dto.AmountDue = rental.Status == RentalStatus.Cancelled ? 0m : RentalGuards.GetOutstandingAmount(rental);
            dto.CanCancel = RentalGuards.CancellationBlock(rental, dto.VoucherAmount, byStaff: false, nowUtc) is null;
            dto.RefundPending = rental.PendingRefund is not null;
            if (!string.IsNullOrWhiteSpace(dto.ContractUrl))
                dto.PublicContractUrl = contracts.CreatePath(dto.Id);
            result.Add(dto);
        }
        return result;
    }
}
