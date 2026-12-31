using System.Net;
using System.Text;
using Microsoft.EntityFrameworkCore;
using SportRental.Admin.Services.Email;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;
using SportRental.Shared.Formatting;

namespace SportRental.Admin.Services.Sales;

/// <summary>Maile o zamówieniu towarów. Sklep demonstracyjny nigdy ich nie wysyła.</summary>
public sealed class SaleMail(
    IDbContextFactory<ApplicationDbContext> factory, IEmailSender sender, IConfiguration configuration, ILogger<SaleMail> logger)
{
    private sealed record Shop(string Name, bool IsDemo, string? Address, string? Phone, string? Email, string? AdminEmail);

    /// <summary>Potwierdzenie zakupu dla klienta i wiadomość dla sklepu. Dwa równoległe wywołania wyślą je tylko raz.</summary>
    internal async Task ConfirmAsync(SaleOrder order, CancellationToken ct)
    {
        if (!await MarkConfirmedAsync(order, DateTime.UtcNow, ct))
            return;
        // Od tej chwili nikt inny nie wyśle tej wiadomości, więc zamknięta karta klienta nie może jej przerwać.
        ct = CancellationToken.None;
        if (await ShopAsync(order.TenantId, ct) is not { IsDemo: false } shop)
            return;

        var delivery = order.Delivery == SaleDelivery.Shipping
            ? "Wyślemy je na podany adres. Gdy nadamy paczkę, dostaniesz jej numer."
            : order.RentalId is not null
                ? "Odbierzesz je razem ze sprzętem."
                : "Damy znać, gdy będzie gotowe do odbioru.";
        var sent = await SendAsync(order, shop, $"Potwierdzenie zamówienia {order.Number}",
            "Dziękujemy za zakup", $"Zamówienie jest opłacone. {delivery}", ct);
        if (!sent)
            await MarkConfirmedAsync(order, null, ct);

        // Bez tej wiadomości sklep dowiedziałby się o zamówieniu dopiero po zajrzeniu do panelu.
        var inbox = string.IsNullOrWhiteSpace(shop.AdminEmail) ? shop.Email : shop.AdminEmail;
        if (string.IsNullOrWhiteSpace(inbox))
            return;
        try
        {
            var task = order.Delivery == SaleDelivery.Shipping ? "Do wysłania" : "Do przygotowania";
            await sender.SendEmailAsync(inbox, $"Nowe zamówienie {order.Number} ({order.TotalAmount.Pln()})",
                Body(order, shop, $"{task}: zamówienie {order.Number}",
                    $"Klient: {order.BuyerName ?? "—"}, {order.BuyerPhone ?? "brak telefonu"}, {order.BuyerEmail ?? "brak e-maila"}.",
                    Link("/admin/sales", "Otwórz zamówienia")));
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Nie udało się powiadomić sklepu o zamówieniu {OrderId}", order.Id);
        }
    }

    /// <summary>Wiadomość o zmianie stanu. Zwraca false tylko wtedy, gdy klient ma adres, a wysyłka się nie udała.</summary>
    internal async Task<bool> StatusAsync(SaleOrder order, CancellationToken ct)
    {
        var (title, text) = order.Status switch
        {
            SaleOrderStatus.Ready => ("Zamówienie czeka na odbiór", "Możesz odebrać je w godzinach otwarcia wypożyczalni."),
            SaleOrderStatus.Shipped => ("Zamówienie jest w drodze", Parcel(order)),
            SaleOrderStatus.Refunded => ("Zwróciliśmy pieniądze za zamówienie",
                $"{(order.ClosedReason is { } reason ? $"Powód: {reason.TrimEnd('.')}. " : string.Empty)}Zwracamy {order.TotalAmount.Pln()}. "
                + "Pieniądze wrócą tą samą drogą, którą została wykonana płatność, zwykle w ciągu kilku dni."
                + (order.RentalId is null ? string.Empty : " Rezerwacja sprzętu pozostaje bez zmian.")),
            _ => (string.Empty, string.Empty)
        };
        if (title.Length == 0 || order.Source == SaleOrderSource.Counter || string.IsNullOrWhiteSpace(order.BuyerEmail) ||
            await ShopAsync(order.TenantId, ct) is not { IsDemo: false } shop)
            return true;

        SaleOrder full;
        await using (var db = factory.CreateSystemDbContext())
        {
            full = await db.SaleOrders.AsNoTracking().Include(o => o.Lines).SingleAsync(o => o.Id == order.Id, ct);
        }
        return await SendAsync(full, shop, $"{title} ({order.Number})", title, text, ct);
    }

    private static string Parcel(SaleOrder order) => (order.Carrier, order.TrackingNumber) switch
    {
        ({ } carrier, { } number) => $"Przewoźnik: {carrier}. Numer paczki: {number}.",
        (null, { } number) => $"Numer paczki: {number}.",
        ({ } carrier, null) => $"Przewoźnik: {carrier}.",
        _ => "Paczka została nadana."
    };

    private async Task<bool> SendAsync(SaleOrder order, Shop shop, string subject, string title, string text, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(order.BuyerEmail))
            return true;
        try
        {
            ct.ThrowIfCancellationRequested();
            await sender.SendEmailAsync(order.BuyerEmail, subject, Body(order, shop, title, text, Link("/my-rentals", "Zobacz zamówienie")),
                replyTo: string.IsNullOrWhiteSpace(shop.Email) ? null : shop.Email);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Nie udało się wysłać maila o zamówieniu {OrderId}", order.Id);
            return false;
        }
    }

    internal static string BodyFor(SaleOrder order, string shopName, string title, string text) =>
        Body(order, new(shopName, false, null, null, null, null), title, text, string.Empty);

    private static string Body(SaleOrder order, Shop shop, string title, string text, string link)
    {
        var rows = new StringBuilder();
        foreach (var line in order.Lines)
            rows.Append(Row($"{line.Name} × {line.Quantity}", line.Subtotal.Pln()));
        if (order.ShippingAmount > 0m)
            rows.Append(Row("Wysyłka", order.ShippingAmount.Pln()));
        rows.Append(Row("Razem", order.TotalAmount.Pln(), strong: true));

        var address = order.Delivery == SaleDelivery.Shipping
            ? $"<p><strong>Adres wysyłki:</strong> {Encode(order.ShippingStreet)}, {Encode(order.ShippingPostalCode)} {Encode(order.ShippingCity)}</p>"
            : shop.Address is null ? string.Empty : $"<p><strong>Odbiór:</strong> {Encode(shop.Address)}</p>";
        var contact = string.Join(", ", new[] { shop.Phone, shop.Email }.Where(c => !string.IsNullOrWhiteSpace(c)).Select(Encode));
        return $"""
            <div style="font-family:Arial,sans-serif;color:#1B2350;max-width:600px;">
                <h2 style="color:#1B2350;">{Encode(title)}</h2>
                <p>{Encode(text)}</p>
                <p><strong>Zamówienie:</strong> {Encode(order.Number)}<br /><strong>Sklep:</strong> {Encode(shop.Name)}</p>
                <table style="border-collapse:collapse;width:100%;">{rows}</table>
                {address}
                {link}
                {(contact.Length == 0 ? string.Empty : $"<p style=\"font-size:13px;color:#595959;\">Pytania o zamówienie: {contact}</p>")}
            </div>
            """;

        static string Row(string name, string amount, bool strong = false)
        {
            var weight = strong ? "font-weight:bold;" : string.Empty;
            return $"<tr><td style=\"padding:6px 0;border-top:1px solid #e3e6ef;{weight}\">{Encode(name)}</td>"
                + $"<td style=\"padding:6px 0;border-top:1px solid #e3e6ef;text-align:right;white-space:nowrap;{weight}\">{Encode(amount)}</td></tr>";
        }
    }

    private string Link(string path, string label) =>
        ClientAppUrlResolver.Resolve(configuration, configuration["Admin:PublicBaseUrl"]) is { Length: > 0 } root
            ? $"<p><a href=\"{Encode(root.TrimEnd('/') + path)}\" style=\"display:inline-block;padding:10px 18px;background:#C83645;color:#fff;text-decoration:none;border-radius:6px;\">{Encode(label)}</a></p>"
            : string.Empty;

    private static string Encode(string? value) => WebUtility.HtmlEncode(value?.Trim() ?? string.Empty);

    private async Task<Shop?> ShopAsync(Guid tenantId, CancellationToken ct)
    {
        await using var db = factory.CreateSystemDbContext();
        var row = await db.Tenants.AsNoTracking().Where(t => t.Id == tenantId)
            .Select(t => new { t.Name, t.IsDemo, Company = db.CompanyInfos.FirstOrDefault(c => c.TenantId == t.Id) })
            .SingleOrDefaultAsync(ct);
        if (row is null)
            return null;
        var place = string.Join(", ", new[] { row.Company?.Address, $"{row.Company?.PostalCode} {row.Company?.City}".Trim() }
            .Where(part => !string.IsNullOrWhiteSpace(part)));
        return new(SaleCatalog.ShopName(row.Company?.Name, row.Name), row.IsDemo, place.Length == 0 ? null : place, row.Company?.PhoneNumber, row.Company?.Email, row.Company?.AdminEmail);
    }

    private Task<bool> MarkConfirmedAsync(SaleOrder order, DateTime? at, CancellationToken ct) =>
        PostgresSerializationRetry.ExecuteConditionalAsync<bool>(factory, async (db, _, token) =>
        {
            var current = await db.SaleOrders.SingleOrDefaultAsync(o => o.Id == order.Id, token);
            if (current is null || at.HasValue == current.ConfirmationSentAtUtc.HasValue)
                return (false, false);
            current.ConfirmationSentAtUtc = at;
            await db.SaveChangesAsync(token);
            return (true, true);
        }, order.TenantId, cancellationToken: ct);
}
