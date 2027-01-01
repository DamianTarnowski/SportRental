using System.Net;
using System.Net.Mail;
using SportRental.Admin.Services;

namespace SportRental.Admin.Services.Email;

/// <summary>Wspólna oprawa maili o zamówieniach i rezerwacjach. Style są w znacznikach, bo programy pocztowe pomijają arkusze.</summary>
internal static class MailFrame
{
    /// <param name="content">Gotowy HTML, np. wiersze z <see cref="Table"/> i <see cref="Button"/>.</param>
    /// <param name="footer">Gotowy HTML pod kreską; pusty nie zostawia kreski.</param>
    internal static string Html(string shop, string title, string text, string content, string footer = "") => $"""
        <div style="background:#F4F6FA;padding:24px 12px;font-family:Outfit,'Segoe UI',Arial,sans-serif;font-size:15px;line-height:1.55;color:#1B2350;">
          <div style="max-width:560px;margin:0 auto;background:#FFFFFF;border:1px solid #DDE2EC;border-radius:16px;overflow:hidden;">
            <div style="padding:16px 24px;background:#1B2350;color:#FFFFFF;font-size:17px;font-weight:bold;">{Encode(shop)}</div>
            <div style="padding:24px;">
              <h2 style="margin:0 0 8px;font-size:22px;line-height:1.3;color:#1B2350;">{Encode(title)}</h2>
              <p style="margin:0 0 16px;">{Encode(text)}</p>
              {content}
            </div>
            {(footer.Length == 0 ? string.Empty : $"<div style=\"padding:14px 24px;border-top:1px solid #DDE2EC;background:#FAFBFD;font-size:13px;color:#5B6B82;\">{footer}</div>")}
          </div>
        </div>
        """;

    internal static string Table(IEnumerable<string> rows) =>
        $"<table role=\"presentation\" style=\"border-collapse:collapse;width:100%;font-size:15px;color:#1B2350;\">{string.Concat(rows)}</table>";

    internal static string Paragraph(string text) => $"<p style=\"margin:16px 0 0;\">{Encode(text)}</p>";

    /// <summary>Stopka z telefonem i adresem sklepu. Pusta, gdy sklep ich nie podał.</summary>
    internal static string Contact(string label, MailShop shop) => Contact(label, shop.Phone, shop.Email);

    internal static string Contact(string label, string? phone, string? email)
    {
        var contact = string.Join(", ", new[] { phone, email }.Where(part => !string.IsNullOrWhiteSpace(part)).Select(Encode));
        return contact.Length == 0 ? string.Empty : $"{Encode(label)}: {contact}";
    }

    /// <summary>Adres do odpowiedzi albo null. Literówka w ustawieniach sklepu nie może zatrzymać całej wiadomości.</summary>
    internal static string? ReplyTo(string? address) => MailAddress.TryCreate(address?.Trim(), out var parsed) ? parsed.Address : null;

    internal static string Row(string name, string value, bool strong = false)
    {
        var look = strong ? "font-weight:bold;font-size:17px;" : string.Empty;
        return $"<tr><td style=\"padding:9px 0;border-top:1px solid #E3E6EF;{look}\">{Encode(name)}</td>"
            + $"<td style=\"padding:9px 0;border-top:1px solid #E3E6EF;text-align:right;white-space:nowrap;{look}\">{Encode(value)}</td></tr>";
    }

    /// <summary>Przycisk do strony aplikacji. Bez ustawionego adresu publicznego nie ma dokąd prowadzić, więc znika.</summary>
    internal static string Button(IConfiguration configuration, string path, string label) =>
        ClientAppUrlResolver.Resolve(configuration, configuration["Admin:PublicBaseUrl"]) is { Length: > 0 } root
            ? Link(root.TrimEnd('/') + path, label)
            : string.Empty;

    internal static string Link(string? url, string label) => string.IsNullOrWhiteSpace(url) ? string.Empty
        : $"<p style=\"margin:20px 0 0;\"><a href=\"{Encode(url)}\" style=\"display:inline-block;padding:12px 22px;background:#C83645;color:#FFFFFF;font-weight:bold;text-decoration:none;border-radius:10px;\">{Encode(label)}</a></p>";

    /// <summary>Stopka maila z prośbą o opinię. Rezygnacja musi być pod ręką.</summary>
    internal static string OptOut(string? url) => string.IsNullOrWhiteSpace(url) ? string.Empty
        : $"Nie chcesz dostawać próśb o opinię? <a href=\"{Encode(url)}\" style=\"color:#5B6B82;\">Zrezygnuj</a>.";

    internal static string Encode(string? value) => WebUtility.HtmlEncode(value?.Trim() ?? string.Empty);
}
