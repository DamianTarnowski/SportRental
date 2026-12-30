using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using SportRental.Admin.Services.Sms;

namespace SportRental.Admin.Tests.Services.Sms;

[Trait("Category", "RequiresLiveServices")]
public class SmsApiSenderIntegrationTests
{
    [Fact]
    public async Task SendAsync_ToRealNumber_ShouldDeliverSms()
    {
        var config = new ConfigurationBuilder()
            .SetBasePath(Path.Combine(Directory.GetCurrentDirectory(), "..", "..", "..", "..", "SportRental.Admin"))
            .AddJsonFile("appsettings.json", optional: false)
            .AddEnvironmentVariables()
            .Build();

        var smsApiSection = config.GetSection("smsApi");
        var settings = new SmsApiSettings
        {
            AuthToken = smsApiSection["authToken"] ?? "",
            IsEnabled = smsApiSection.GetValue<bool>("isEnabled"),
            SendConfirmationAttempts = smsApiSection.GetValue<int?>("sendConfirmationAttempts") ?? 3,
            SenderName = smsApiSection["senderName"] ?? "Test"
        };

        var phoneNumber = Environment.GetEnvironmentVariable("SR_TEST_SMS_PHONE");
        if (!settings.IsEnabled || string.IsNullOrWhiteSpace(settings.AuthToken) || string.IsNullOrWhiteSpace(phoneNumber))
        {
            Assert.Fail("smsApi not enabled, authToken missing, or SR_TEST_SMS_PHONE environment variable not set.");
            return;
        }

        var logger = new Mock<ILogger<SmsApiSender>>().Object;
        var sender = new SmsApiSender(Options.Create(settings), logger);

        var message = $"SportRental SMSAPI test - {DateTime.UtcNow:HH:mm:ss} UTC";

        var act = async () => await sender.SendAsync(phoneNumber, message);
        await act.Should().NotThrowAsync();
    }
}
