using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;
using SportRental.Admin.Services.Auth;
using SportRental.Admin.Services.Contracts;
using SportRental.Admin.Services.Rentals;
using SportRental.Infrastructure.Data;
using SportRental.Shared.Models;

namespace SportRental.Admin.Api;

public static partial class Endpoints
{
    private static void MapCustomerRentalEndpoints(RouteGroupBuilder api)
    {
        api.MapGet("/my-rentals/history", [Authorize(AuthenticationSchemes = ApiAuthSchemes)] async (
            ClaimsPrincipal user, IDbContextFactory<ApplicationDbContext> factory, IContractAccessLinkService contracts,
            TimeProvider clock, int? page, string? status, string? q, CancellationToken ct) =>
        {
            if (user.GetCustomerId() is not Guid customer || customer == Guid.Empty)
                return Results.Forbid();

            var request = new RentalHistoryRequest { Page = page ?? 1, Search = q ?? "", Status = status ?? "all" };
            await using var db = await factory.CreateDbContextAsync(ct);
            var history = new CustomerRentalHistory(db.EnableSystemCrossTenantAccess(), customer, contracts, clock.GetUtcNow().UtcDateTime);
            return Results.Ok(await history.PageAsync(request, ct));
        });

        // Keep the original list response. Optional selection limits the payload
        // for one detail page or a receipt. The account always comes from the caller.
        api.MapGet("/my-rentals", [Authorize(AuthenticationSchemes = ApiAuthSchemes)] async (
            ClaimsPrincipal user, IDbContextFactory<ApplicationDbContext> factory, IContractAccessLinkService contracts,
            TimeProvider clock, string? status, DateTime? from, DateTime? to, string? ids, Guid? orderId, CancellationToken ct) =>
        {
            if (user.GetCustomerId() is not Guid customer || customer == Guid.Empty)
                return Results.Forbid();
            if (orderId == Guid.Empty || orderId.HasValue && ids is not null)
                return Results.BadRequest(new { error = "Wybierz zamówienie albo listę wypożyczeń." });

            Guid[]? selection = null;
            if (ids is not null)
            {
                var values = ids.Split(',', CheckoutLimits.Shops + 1, StringSplitOptions.TrimEntries);
                if (values.Length > CheckoutLimits.Shops)
                    return Results.BadRequest(new { error = CheckoutLimits.TooManyShops });
                selection = new Guid[values.Length];
                for (var index = 0; index < values.Length; index++)
                {
                    if (!Guid.TryParse(values[index], out selection[index]) || selection[index] == Guid.Empty)
                        return Results.BadRequest(new { error = "Nieprawidłowy identyfikator wypożyczenia." });
                }
            }

            await using var db = await factory.CreateDbContextAsync(ct);
            var history = new CustomerRentalHistory(db.EnableSystemCrossTenantAccess(), customer, contracts, clock.GetUtcNow().UtcDateTime);
            return Results.Ok(await history.ReadAsync(status, from, to, orderId, selection, ct));
        });
    }
}
