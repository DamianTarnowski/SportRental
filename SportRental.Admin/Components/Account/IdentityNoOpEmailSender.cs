using System.Net;
using SportRental.Infrastructure.Data;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.UI.Services;
using MailFrame = SportRental.Admin.Services.Email.MailFrame;

namespace SportRental.Admin.Components.Account
{
    internal sealed class IdentityNoOpEmailSender : IEmailSender<ApplicationUser>
    {
        private readonly IEmailSender _emailSender;

        public IdentityNoOpEmailSender(IEmailSender emailSender)
        {
            _emailSender = emailSender;
        }

        public Task SendConfirmationLinkAsync(ApplicationUser user, string email, string confirmationLink) =>
            _emailSender.SendEmailAsync(email, "Potwierdź adres e-mail w RentSpot", Body("Potwierdź adres e-mail",
                "To ostatni krok zakładania konta. Kliknij przycisk, a potem się zaloguj.",
                Link(confirmationLink, "Potwierdzam adres"), "Jeśli to nie Ty zakładasz konto, zignoruj tę wiadomość."));

        public Task SendPasswordResetLinkAsync(ApplicationUser user, string email, string resetLink) =>
            _emailSender.SendEmailAsync(email, "Nowe hasło do RentSpot", Body("Ustaw nowe hasło",
                "Kliknij przycisk i wpisz nowe hasło.",
                Link(resetLink, "Ustaw nowe hasło"), "Jeśli to nie Twoja prośba, zignoruj tę wiadomość. Hasło się nie zmieni."));

        public Task SendPasswordResetCodeAsync(ApplicationUser user, string email, string resetCode) =>
            _emailSender.SendEmailAsync(email, "Kod do zmiany hasła w RentSpot", Body("Kod do zmiany hasła",
                "Wpisz ten kod na stronie zmiany hasła.",
                $"<p style=\"margin:0;font-size:24px;font-weight:bold;letter-spacing:2px;\">{resetCode}</p>",
                "Jeśli to nie Twoja prośba, zignoruj tę wiadomość. Hasło się nie zmieni."));

        private static string Body(string title, string text, string content, string footer) =>
            MailFrame.Html("RentSpot", title, text, content, MailFrame.Encode(footer));

        // Strony konta podają adres już zakodowany dla HTML.
        private static string Link(string encodedUrl, string label) => MailFrame.Link(WebUtility.HtmlDecode(encodedUrl), label);
    }
}
