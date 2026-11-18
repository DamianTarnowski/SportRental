using Microsoft.AspNetCore.Authorization;
using SportRental.Admin.Services.Sms;

namespace SportRental.Admin.Api
{
    /// <summary>
    /// Endpointy dla callbacków SMSAPI (raporty doręczeń)
    /// Dokumentacja: https://www.smsapi.pl/docs#9-raporty-callback
    /// </summary>
    public static class SmsApiCallbackEndpoints
    {
        private const int MaxLogFieldLength = 128;

        public static IEndpointRouteBuilder MapSmsApiCallbacks(this IEndpointRouteBuilder app)
        {
            var sms = app.MapGroup("/api/sms")
                .AllowAnonymous() // SMSAPI wywołuje ten endpoint bez autoryzacji
                .RequireRateLimiting("api");

            // Callback dla raportów doręczeń SMS (POST oraz GET).
            // SMSAPI wysyła raporty jako GET query string (domyślnie) lub POST form-data / query string
            // i wymaga odpowiedzi HTTP 200 z literalną treścią "OK" (text/plain).
            sms.MapPost("/callback", [AllowAnonymous] async (
                HttpContext context,
                ILogger<SmsDeliveryReport> logger) =>
            {
                var report = await ParseReportAsync(context);
                LogReport(logger, report);
                return Results.Text("OK", "text/plain; charset=utf-8");
            });

            sms.MapGet("/callback", [AllowAnonymous] async (
                HttpContext context,
                ILogger<SmsDeliveryReport> logger) =>
            {
                if (context.Request.Query.ContainsKey("MsgId") || context.Request.Query.ContainsKey("status"))
                {
                    var report = await ParseReportAsync(context);
                    LogReport(logger, report);
                }

                return Results.Text("OK", "text/plain; charset=utf-8");
            });

            return app;
        }

        private static async Task<SmsDeliveryReport> ParseReportAsync(HttpContext context)
        {
            var report = new SmsDeliveryReport();
            if (context.Request.HasFormContentType)
            {
                var form = await context.Request.ReadFormAsync(context.RequestAborted);
                report.MsgId = SanitizeForLog(form["MsgId"].FirstOrDefault());
                report.Status = SanitizeForLog(form["status"].FirstOrDefault());
                report.To = SanitizeForLog(form["to"].FirstOrDefault());
                report.DoneDate = SanitizeForLog(form["donedate"].FirstOrDefault());
                report.Idx = SanitizeForLog(form["idx"].FirstOrDefault());
                report.Username = SanitizeForLog(form["username"].FirstOrDefault());
                if (int.TryParse(form["parts"].FirstOrDefault(), out var parts))
                    report.Parts = parts;
            }
            else
            {
                var query = context.Request.Query;
                report.MsgId = SanitizeForLog(query["MsgId"].FirstOrDefault());
                report.Status = SanitizeForLog(query["status"].FirstOrDefault());
                report.To = SanitizeForLog(query["to"].FirstOrDefault());
                report.DoneDate = SanitizeForLog(query["donedate"].FirstOrDefault());
                report.Idx = SanitizeForLog(query["idx"].FirstOrDefault());
                report.Username = SanitizeForLog(query["username"].FirstOrDefault());
                if (int.TryParse(query["parts"].FirstOrDefault(), out var parts))
                    report.Parts = parts;
            }

            return report;
        }

        private static void LogReport(ILogger<SmsDeliveryReport> logger, SmsDeliveryReport report)
        {
            logger.LogInformation(
                "SMS Delivery Report received - MsgId: {MsgId}, Status: {Status}, To: {To}, DoneDate: {DoneDate}",
                report.MsgId,
                report.Status,
                report.To,
                report.DoneDate);
        }

        private static string? SanitizeForLog(string? raw)
        {
            if (string.IsNullOrEmpty(raw))
                return raw;

            Span<char> buffer = stackalloc char[Math.Min(raw.Length, MaxLogFieldLength)];
            var count = 0;
            foreach (var ch in raw)
            {
                if (count >= buffer.Length)
                    break;
                buffer[count++] = char.IsControl(ch) ? ' ' : ch;
            }

            return new string(buffer[..count]).Trim();
        }
    }
}
