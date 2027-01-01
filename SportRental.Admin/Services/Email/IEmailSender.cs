using Microsoft.AspNetCore.Identity.UI.Services;

namespace SportRental.Admin.Services.Email
{
    public interface IEmailSender : Microsoft.AspNetCore.Identity.UI.Services.IEmailSender
    {
        Task SendEmailAsync(string email, string subject, string htmlMessage, string? replyTo) =>
            SendEmailAsync(email, subject, htmlMessage);

        Task SendEmailWithAttachmentAsync(string email, string subject, string htmlMessage, string? attachmentPath = null);
        Task SendEmailWithAttachmentAsync(string email, string subject, string htmlMessage, string? attachmentPath, string? replyTo) =>
            SendEmailWithAttachmentAsync(email, subject, htmlMessage, attachmentPath);
        Task SendRentalContractAsync(string email, string customerName, byte[] contractPdf);
        Task SendReminderAsync(string email, string customerName, string reminderText);

        /// <summary>
        /// Mail wysyłany natychmiast po zwrocie sprzętu — podziękowanie + CTA do wystawienia opinii.
        /// </summary>
        Task SendReturnThankYouAsync(string email, string customerName, string? reviewUrl, string? optOutUrl, string? companyName);
    }
}