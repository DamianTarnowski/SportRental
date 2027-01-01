using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;
using SportRental.Admin.Services.Auth;
using SportRental.Admin.Services.Sales;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;
using SportRental.Shared.Models;

namespace SportRental.Admin.Api;

public static partial class Endpoints
{
    private const int GoodsLimit = 60;

    private static void MapGoods(IEndpointRouteBuilder api)
    {
        // Oferta ze wszystkich wypożyczalni. Parametr tenantId zawęża ją, ale nie jest wymagany.
        api.MapGet("/goods", (IDbContextFactory<ApplicationDbContext> factory, Guid? tenantId, Guid[]? ids, string? search, int? take, CancellationToken ct) =>
            GetGoodsAsync(factory, tenantId, ids, search, take, ct));

        api.MapGet("/my-purchases", [Authorize(AuthenticationSchemes = ApiAuthSchemes)] async (
            IDbContextFactory<ApplicationDbContext> factory, ClaimsPrincipal user, CancellationToken ct) =>
        {
            if (user.GetCustomerId() is not Guid customer || customer == Guid.Empty)
                return Results.Forbid();
            await using var db = await factory.CreateDbContextAsync(ct);
            return Results.Ok(await ReadPurchasesAsync(db, db.SaleOrders.IgnoreQueryFilters().Where(o => o.CustomerId == customer), ct));
        });
    }

    internal static async Task<IResult> GetGoodsAsync(
        IDbContextFactory<ApplicationDbContext> factory, Guid? tenantId, Guid[]? ids, string? search, int? take, CancellationToken ct)
    {
        if (ids is { Length: > SaleCatalog.MaxLines } || search is { Length: > 100 })
            return Results.BadRequest(new { error = "Zawęź listę towarów." });
        await using var db = await factory.CreateDbContextAsync(ct);
        return Results.Ok(await SaleCatalog.ReadAsync(db, tenantId, ids, search, take ?? GoodsLimit, ct));
    }

    internal static async Task<List<PurchaseDto>> ReadPurchasesAsync(ApplicationDbContext db, IQueryable<SaleOrder> source, CancellationToken ct)
    {
        var rows = await source.AsNoTracking().OrderByDescending(o => o.CreatedAtUtc).ThenBy(o => o.Id).Take(100)
            .Select(o => new
            {
                Order = o,
                Lines = o.Lines.OrderBy(l => l.Name).ThenBy(l => l.Id)
                    .Select(l => new PurchaseLineDto(l.SaleProductId, l.Name, l.Quantity, l.UnitPrice, l.Subtotal)).ToList(),
                Shop = db.Tenants.IgnoreQueryFilters().Where(t => t.Id == o.TenantId).Select(t => t.Name).FirstOrDefault(),
                Company = db.CompanyInfos.IgnoreQueryFilters().Where(c => c.TenantId == o.TenantId)
                    .Select(c => new { c.Name, c.Address, c.PostalCode, c.City, c.PhoneNumber, c.Email }).FirstOrDefault()
            })
            .ToListAsync(ct);
        return [.. rows.Select(row => new PurchaseDto
        {
            Id = row.Order.Id,
            Number = row.Order.Number,
            TenantId = row.Order.TenantId,
            ShopName = SaleCatalog.ShopName(row.Company?.Name, row.Shop),
            ShopAddress = string.Join(", ", new[] { row.Company?.Address, $"{row.Company?.PostalCode} {row.Company?.City}".Trim() }
                .Where(part => !string.IsNullOrWhiteSpace(part))) is { Length: > 0 } place ? place : null,
            ShopPhone = row.Company?.PhoneNumber,
            ShopEmail = row.Company?.Email,
            RentalId = row.Order.RentalId,
            CheckoutReference = row.Order.CheckoutSessionId,
            Status = row.Order.Status switch
            {
                SaleOrderStatus.Ready => PurchaseStatus.Ready,
                SaleOrderStatus.Shipped => PurchaseStatus.Shipped,
                SaleOrderStatus.Completed => PurchaseStatus.Completed,
                SaleOrderStatus.Cancelled => PurchaseStatus.Cancelled,
                SaleOrderStatus.Refunded => PurchaseStatus.Refunded,
                _ => PurchaseStatus.Paid
            },
            Shipping = row.Order.Delivery == SaleDelivery.Shipping,
            Address = row.Order.ShippingStreet is null ? null
                : new(row.Order.ShippingStreet, row.Order.ShippingPostalCode ?? string.Empty, row.Order.ShippingCity ?? string.Empty),
            Carrier = row.Order.Carrier,
            TrackingNumber = row.Order.TrackingNumber,
            ItemsAmount = row.Order.ItemsAmount,
            ShippingAmount = row.Order.ShippingAmount,
            TotalAmount = row.Order.TotalAmount,
            ClosedReason = row.Order.ClosedReason,
            CreatedAtUtc = row.Order.CreatedAtUtc,
            Lines = row.Lines
        })];
    }
}
