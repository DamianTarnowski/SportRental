using System.Net;
using System.Net.Mail;
using System.Text.RegularExpressions;
using MimeKit;
using MailKit.Net.Smtp;
using SmtpClient = MailKit.Net.Smtp.SmtpClient;

namespace SportRental.Admin.Services.Email
{
    public class SmtpEmailSender : IEmailSender
    {
        // Domyślne dwie minuty zatrzymałyby stronę, na której ktoś właśnie anuluje rezerwację.
        private const int TimeoutMs = 20_000;

        private readonly IConfiguration _configuration;
        private readonly ILogger<SmtpEmailSender> _logger;

        public SmtpEmailSender(IConfiguration configuration, ILogger<SmtpEmailSender> logger)
        {
            _configuration = configuration;
            _logger = logger;
        }

        public Task SendEmailAsync(string email, string subject, string htmlMessage) =>
            SendEmailCoreAsync(email, subject, htmlMessage, attachmentPath: null, replyTo: null);

        public Task SendEmailAsync(string email, string subject, string htmlMessage, string? replyTo) =>
            SendEmailCoreAsync(email, subject, htmlMessage, attachmentPath: null, replyTo: replyTo);

        public Task SendEmailWithAttachmentAsync(string email, string subject, string htmlMessage, string? attachmentPath = null) =>
            SendEmailCoreAsync(email, subject, htmlMessage, attachmentPath, replyTo: null);

        public Task SendEmailWithAttachmentAsync(string email, string subject, string htmlMessage, string? attachmentPath, string? replyTo) =>
            SendEmailCoreAsync(email, subject, htmlMessage, attachmentPath, replyTo);

        private async Task SendEmailCoreAsync(
            string email,
            string subject,
            string htmlMessage,
            string? attachmentPath,
            string? replyTo)
        {
            if (string.IsNullOrWhiteSpace(email))
                throw new ArgumentException("Email address cannot be null or empty.", nameof(email));
            if (string.IsNullOrWhiteSpace(subject))
                throw new ArgumentException("Subject cannot be null or empty.", nameof(subject));
            if (string.IsNullOrWhiteSpace(htmlMessage))
                throw new ArgumentException("Message cannot be null or empty.", nameof(htmlMessage));

            EnsureValidEmail(email);
            MailboxAddress? replyToMailbox = null;
            if (!string.IsNullOrWhiteSpace(replyTo))
            {
                var sanitizedReplyTo = replyTo.Replace('\r', ' ').Replace('\n', ' ').Trim();
                if (!MailAddress.TryCreate(sanitizedReplyTo, out var parsedReplyTo))
                {
                    throw new ArgumentException("Invalid reply-to email format.", nameof(replyTo));
                }

                replyToMailbox = new MailboxAddress(parsedReplyTo.DisplayName, parsedReplyTo.Address);
            }

            try
            {
                var smtpSettings = GetSmtpSettings();

                var message = new MimeMessage();
                message.From.Add(new MailboxAddress(smtpSettings.SenderName, smtpSettings.SenderEmail));
                message.To.Add(new MailboxAddress("", email));
                if (replyToMailbox is not null)
                {
                    message.ReplyTo.Add(replyToMailbox);
                }
                message.Subject = subject.Replace('\r', ' ').Replace('\n', ' ').Trim();

                var bodyBuilder = new BodyBuilder();

                if (htmlMessage.Contains("<html>", StringComparison.OrdinalIgnoreCase) ||
                    htmlMessage.Contains("<p>", StringComparison.OrdinalIgnoreCase) ||
                    htmlMessage.Contains("<br", StringComparison.OrdinalIgnoreCase) ||
                    htmlMessage.Contains("<h", StringComparison.OrdinalIgnoreCase) ||
                    htmlMessage.Contains("<div", StringComparison.OrdinalIgnoreCase))
                {
                    bodyBuilder.HtmlBody = htmlMessage;
                    bodyBuilder.TextBody = HtmlToPlainText(htmlMessage);
                }
                else
                {
                    bodyBuilder.TextBody = htmlMessage;
                }

                if (!string.IsNullOrEmpty(attachmentPath) && File.Exists(attachmentPath))
                {
                    bodyBuilder.Attachments.Add(attachmentPath);
                }

                message.Body = bodyBuilder.ToMessageBody();

                using var client = new SmtpClient { Timeout = TimeoutMs };
                var secureOption = ResolveSecureSocketOptions(smtpSettings);
                await client.ConnectAsync(smtpSettings.Host, smtpSettings.Port, secureOption);

                await AuthenticateIfConfiguredAsync(client, smtpSettings);

                await client.SendAsync(message);
                await client.DisconnectAsync(true);

                _logger.LogInformation("Email wysłany pomyślnie do {Email}", email);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Błąd podczas wysyłania emaila do {Email}", email);
                throw;
            }
        }

        public async Task SendRentalContractAsync(string email, string customerName, byte[] contractPdf)
        {
            if (string.IsNullOrWhiteSpace(email))
                throw new ArgumentException("Email address cannot be null or empty.", nameof(email));
            if (string.IsNullOrWhiteSpace(customerName))
                throw new ArgumentException("Customer name cannot be null or empty.", nameof(customerName));
            if (contractPdf == null || contractPdf.Length == 0)
                throw new ArgumentException("Contract PDF cannot be null or empty.", nameof(contractPdf));

            EnsureValidEmail(email);

            try
            {
                var smtpSettings = GetSmtpSettings();

                var message = new MimeMessage();
                message.From.Add(new MailboxAddress(smtpSettings.SenderName, smtpSettings.SenderEmail));
                message.To.Add(new MailboxAddress(customerName, email));
                message.Subject = "Nowa umowa wypożyczenia SportRental";

                var encodedCustomer = WebUtility.HtmlEncode(customerName);
                var bodyBuilder = new BodyBuilder();
                bodyBuilder.HtmlBody = $@"
                    <div style=""font-family:Arial,sans-serif;color:#1B2350;max-width:560px;margin:0 auto;"">
                        <h2 style=""color:#1B2350;"">Dzień dobry {encodedCustomer}!</h2>
                        <p>W załączniku znajduje się umowa wypożyczenia sprzętu sportowego.</p>
                        <p>Prosimy o zapoznanie się z treścią umowy.</p>
                        <p style=""margin-top:24px;"">Pozdrawiamy,<br>Zespół RentSpot</p>
                    </div>";
                bodyBuilder.TextBody = HtmlToPlainText(bodyBuilder.HtmlBody);
                bodyBuilder.Attachments.Add("umowa_najmu.pdf", contractPdf, ContentType.Parse("application/pdf"));

                message.Body = bodyBuilder.ToMessageBody();

                using var client = new SmtpClient { Timeout = TimeoutMs };
                var secureOption = ResolveSecureSocketOptions(smtpSettings);
                await client.ConnectAsync(smtpSettings.Host, smtpSettings.Port, secureOption);

                await AuthenticateIfConfiguredAsync(client, smtpSettings);

                await client.SendAsync(message);
                await client.DisconnectAsync(true);

                _logger.LogInformation("Umowa wysłana emailem do {Email} dla klienta {CustomerName}", email, customerName);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Błąd podczas wysyłania umowy do {Email}", email);
                throw;
            }
        }

        public async Task SendReminderAsync(string email, string customerName, string reminderText)
        {
            if (string.IsNullOrWhiteSpace(email))
                throw new ArgumentException("Email address cannot be null or empty.", nameof(email));
            if (string.IsNullOrWhiteSpace(customerName))
                throw new ArgumentException("Customer name cannot be null or empty.", nameof(customerName));
            if (string.IsNullOrWhiteSpace(reminderText))
                throw new ArgumentException("Reminder text cannot be null or empty.", nameof(reminderText));

            var subject = "Przypomnienie o zwrocie sprzętu - SportRental";
            var htmlBody = $@"
                <h2>Dzień dobry {customerName}!</h2>
                <p>{reminderText}</p>
                <br>
                <p>Pozdrawiamy,<br>
                Zespół SportRental</p>";

            await SendEmailAsync(email, subject, htmlBody);
        }

        public async Task SendReturnThankYouAsync(string email, string customerName, string? reviewUrl, string? optOutUrl, string? companyName)
        {
            if (string.IsNullOrWhiteSpace(email)) throw new ArgumentException("Email address cannot be null or empty.", nameof(email));
            if (string.IsNullOrWhiteSpace(customerName)) throw new ArgumentException("Customer name cannot be null or empty.", nameof(customerName));

            var company = string.IsNullOrWhiteSpace(companyName) ? "RentSpot" : companyName;
            var encodedCustomer = WebUtility.HtmlEncode(customerName);
            var encodedCompany = WebUtility.HtmlEncode(company);
            var subject = $"Dziękujemy za skorzystanie z naszych usług — {company}";

            var reviewCta = string.IsNullOrEmpty(reviewUrl)
                ? string.Empty
                : $@"<p style=""margin:24px 0;"">
                        <a href=""{reviewUrl}""
                           style=""display:inline-block;padding:14px 26px;background:#C83645;color:#ffffff;text-decoration:none;border-radius:8px;font-weight:700;font-size:16px;"">
                            Wystaw opinię
                        </a>
                     </p>";

            var optOutBlock = string.IsNullOrEmpty(optOutUrl)
                ? string.Empty
                : $@"<p style=""font-size:12px;color:#595959;margin-top:24px;"">
                        Jeśli nie chcesz otrzymywać od nas maili z prośbą o opinię,
                        <a href=""{optOutUrl}"" style=""color:#595959;"">zrezygnuj tutaj</a>.
                     </p>";

            var htmlBody = $@"
                <div style=""font-family:Arial,sans-serif;color:#1B2350;max-width:560px;margin:0 auto;"">
                    <h2 style=""color:#1B2350;"">Dzień dobry {encodedCustomer}!</h2>
                    <p>Potwierdzamy przyjęcie zwrotu sprzętu. <strong>Dziękujemy, że wybrałeś/aś {encodedCompany}</strong> — mamy nadzieję, że wypożyczenie spełniło Twoje oczekiwania.</p>
                    <p>Jeśli masz chwilę, prosimy o krótką opinię — 3 oceny (jakość sprzętu, cena, obsługa) i opcjonalny komentarz. Twoja opinia pomaga nam się rozwijać i innym klientom wybrać dobrze.</p>
                    {reviewCta}
                    <p>Pozdrawiamy,<br/>Zespół {encodedCompany}</p>
                    {optOutBlock}
                </div>";

            await SendEmailAsync(email, subject, htmlBody);
        }

        private static MailKit.Security.SecureSocketOptions ResolveSecureSocketOptions(SmtpSettings smtpSettings)
        {
            if (!smtpSettings.UseSsl && IsLoopbackHost(smtpSettings.Host))
            {
                return MailKit.Security.SecureSocketOptions.None;
            }

            return smtpSettings.Port == 587
                ? MailKit.Security.SecureSocketOptions.StartTls
                : (smtpSettings.UseSsl ? MailKit.Security.SecureSocketOptions.SslOnConnect : MailKit.Security.SecureSocketOptions.Auto);
        }

        private static bool IsLoopbackHost(string? host) =>
            string.Equals(host, "127.0.0.1", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(host, "::1", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase);

        internal static string HtmlToPlainText(string html)
        {
            if (string.IsNullOrWhiteSpace(html))
            {
                return string.Empty;
            }

            var withoutBlocks = Regex.Replace(
                html,
                @"<\s*(style|script)\b[^>]*>[\s\S]*?<\s*/\s*\1\s*>",
                string.Empty,
                RegexOptions.IgnoreCase);

            var withLinks = Regex.Replace(
                withoutBlocks,
                @"<\s*a\b[^>]*\bhref\s*=\s*[""']([^""']+)[""'][^>]*>([\s\S]*?)<\s*/\s*a\s*>",
                static match =>
                {
                    var href = WebUtility.HtmlDecode(match.Groups[1].Value).Trim();
                    var innerText = WebUtility.HtmlDecode(Regex.Replace(match.Groups[2].Value, @"<[^>]+>", string.Empty)).Trim();
                    if (string.IsNullOrEmpty(href))
                    {
                        return innerText;
                    }

                    if (string.IsNullOrEmpty(innerText) || string.Equals(innerText, href, StringComparison.OrdinalIgnoreCase))
                    {
                        return href;
                    }

                    return $"{innerText} ({href})";
                },
                RegexOptions.IgnoreCase);

            // Bez odstępu między komórkami „× 1” i „19,90 zł” czytałoby się jako „119,90 zł”.
            var withCells = Regex.Replace(
                withLinks,
                @"<\s*/\s*t[dh]\s*>\s*(?=<\s*t[dh]\b)",
                ": ",
                RegexOptions.IgnoreCase);
            var withBreaks = Regex.Replace(
                withCells,
                @"<\s*(br|/p|/div|/h[1-6]|/li|/tr)\b[^>]*>",
                "\n",
                RegexOptions.IgnoreCase);
            var stripped = Regex.Replace(withBreaks, @"<[^>]+>", string.Empty);
            var decoded = WebUtility.HtmlDecode(stripped);
            var lines = decoded
                .Split('\n', StringSplitOptions.TrimEntries)
                .Where(static l => l.Length > 0);
            return string.Join("\n", lines);
        }

        private static void EnsureValidEmail(string email)
        {
            if (!MailAddress.TryCreate(email, out _))
            {
                throw new ArgumentException("Invalid email format.", nameof(email));
            }
        }

        private static Task AuthenticateIfConfiguredAsync(SmtpClient client, SmtpSettings settings)
        {
            if (string.IsNullOrEmpty(settings.Username))
            {
                return Task.CompletedTask;
            }

            if (string.IsNullOrEmpty(settings.Password))
            {
                throw new InvalidOperationException(
                    "Email:Smtp:Password is required when Email:Smtp:Username is configured.");
            }

            return client.AuthenticateAsync(settings.Username, settings.Password);
        }

        private SmtpSettings GetSmtpSettings()
        {
            return new SmtpSettings
            {
                Host = _configuration["Email:Smtp:Host"] ?? "localhost",
                Port = int.Parse(_configuration["Email:Smtp:Port"] ?? "587"),
                UseSsl = bool.Parse(_configuration["Email:Smtp:UseSsl"] ?? _configuration["Email:Smtp:EnableSsl"] ?? "true"),
                Username = _configuration["Email:Smtp:Username"],
                Password = _configuration["Email:Smtp:Password"],
                SenderEmail = _configuration["Email:Smtp:SenderEmail"] ?? "sportrental@localhost",
                SenderName = _configuration["Email:Smtp:SenderName"] ?? "SportRental"
            };
        }

        private class SmtpSettings
        {
            public string Host { get; set; } = string.Empty;
            public int Port { get; set; }
            public bool UseSsl { get; set; }
            public string? Username { get; set; }
            public string? Password { get; set; }
            public string SenderEmail { get; set; } = string.Empty;
            public string SenderName { get; set; } = string.Empty;
        }
    }
}
