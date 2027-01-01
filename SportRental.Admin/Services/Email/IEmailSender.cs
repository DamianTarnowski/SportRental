using Microsoft.AspNetCore.Identity.UI.Services;

namespace SportRental.Admin.Services.Email
{
    /// <summary>Czego dotyczy przypomnienie. Bez tego klient nie wie, kto do niego pisze, co ma oddać i dokąd.</summary>
    public sealed record ReturnReminder(
        string ShopName, string? Address, string? Phone, string? Email, DateTime EndUtc, IReadOnlyList<(string Name, int Quantity)> Equipment);

    public interface IEmailSender : Microsoft.AspNetCore.Identity.UI.Services.IEmailSender
    {
        Task SendEmailAsync(string email, string subject, string htmlMessage, string? replyTo) =>
            SendEmailAsync(email, subject, htmlMessage);

        Task SendEmailWithAttachmentAsync(string email, string subject, string htmlMessage, string? attachmentPath = null);
        Task SendEmailWithAttachmentAsync(string email, string subject, string htmlMessage, string? attachmentPath, string? replyTo) =>
            SendEmailWithAttachmentAsync(email, subject, htmlMessage, attachmentPath);
        Task SendRentalContractAsync(string email, string customerName, byte[] contractPdf);
        Task SendReminderAsync(string email, string customerName, string reminderText, ReturnReminder? about = null);

        /// <summary>
        /// Mail wysyłany natychmiast po zwrocie sprzętu — podziękowanie + CTA do wystawienia opinii.
        /// </summary>
        Task SendReturnThankYouAsync(string email, string customerName, string? reviewUrl, string? optOutUrl, string? companyName);
    }
}