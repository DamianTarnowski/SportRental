using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using MimeKit;
using SportRental.Admin.Components.Account;
using SportRental.Admin.Services.Email;

namespace SportRental.Admin.Tests.Services.Email;

public sealed class SmtpEmailSenderTests
{
    [Fact]
    public void Constructor_WithValidConfiguration_ShouldInitialize()
    {
        var sender = CreateSender(12345);
        sender.Should().NotBeNull();
    }

    [Theory]
    [InlineData("", "subject", "message")]
    [InlineData(null, "subject", "message")]
    [InlineData("test@test.com", "", "message")]
    [InlineData("test@test.com", null, "message")]
    [InlineData("test@test.com", "subject", "")]
    [InlineData("test@test.com", "subject", null)]
    public async Task SendEmailAsync_WithInvalidParameters_ShouldThrowArgumentException(
        string? email, string? subject, string? message)
    {
        var sender = CreateSender(12345);
        await sender.Invoking(x => x.SendEmailAsync(email!, subject!, message!))
            .Should().ThrowAsync<ArgumentException>();
    }

    [Theory]
    [InlineData("invalid-email")]
    [InlineData("@test.com")]
    [InlineData("test@")]
    [InlineData("test.com")]
    public async Task SendEmailAsync_WithInvalidEmailFormat_ShouldThrowArgumentException(string invalidEmail)
    {
        var sender = CreateSender(12345);
        await sender.Invoking(x => x.SendEmailAsync(invalidEmail, "subject", "message"))
            .Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task SendEmailAsync_DeliversMimeMessageToLoopbackSmtpServer()
    {
        await using var smtp = new LoopbackSmtpServer();
        var sender = CreateSender(smtp.Port);

        await sender.SendEmailAsync("recipient@test.local", "Test Subject", "<p>Wiadomość testowa</p>");

        smtp.ReceivedPayloads.Should().ContainSingle();
        smtp.ReceivedPayloads.Single().Should().Contain("Subject: Test Subject")
            .And.Contain("recipient@test.local");
    }

    [Fact]
    public async Task SendEmailAsync_WithReplyTo_EmitsReplyToHeaderOnLoopbackSmtpServerAndRejectsInvalidReplyTo()
    {
        await using var smtp = new LoopbackSmtpServer();
        var sender = CreateSender(smtp.Port);

        await sender.SendEmailAsync(
            "owner@test.local",
            "Zapytanie\r\nkontaktowe",
            "<p>Treść zapytania klienta</p>",
            replyTo: "Jan Klient <klient-kontakt@test.local>");

        smtp.ReceivedPayloads.Should().ContainSingle();
        smtp.ReceivedPayloads.Single().Should()
            .Contain("owner@test.local")
            .And.Contain("Subject: Zapytanie  kontaktowe")
            .And.Contain("klient-kontakt@test.local");

        await sender.Invoking(s => s.SendEmailAsync(
                "owner@test.local",
                "Zapytanie",
                "<p>Test</p>",
                replyTo: "niepoprawny-adres"))
            .Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task SendRentalContractAsync_DeliversPdfAttachmentToLoopbackSmtpServer()
    {
        await using var smtp = new LoopbackSmtpServer();
        var sender = CreateSender(smtp.Port);
        var contractPdf = "%PDF-1.4 synthetic contract"u8.ToArray();

        await sender.SendRentalContractAsync("customer@test.local", "Jan Kowalski", contractPdf);

        smtp.ReceivedPayloads.Should().ContainSingle();
        smtp.ReceivedPayloads.Single().Should().Contain("customer@test.local")
            .And.Contain("application/pdf");
    }

    [Theory]
    [InlineData("", "Jan Kowalski")]
    [InlineData(null, "Jan Kowalski")]
    [InlineData("test@test.com", "")]
    [InlineData("test@test.com", null)]
    public async Task SendRentalContractAsync_WithInvalidParameters_ShouldThrowArgumentException(
        string? email, string? customerName)
    {
        var sender = CreateSender(12345);
        var contractPdf = new byte[] { 1, 2, 3 };

        await sender.Invoking(x => x.SendRentalContractAsync(email!, customerName!, contractPdf))
            .Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task SendRentalContractAsync_WithNullOrEmptyPdf_ShouldThrowArgumentException()
    {
        var sender = CreateSender(12345);

        await sender.Invoking(x => x.SendRentalContractAsync("test@test.com", "Jan Kowalski", null!))
            .Should().ThrowAsync<ArgumentException>();

        await sender.Invoking(x => x.SendRentalContractAsync("test@test.com", "Jan Kowalski", Array.Empty<byte>()))
            .Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task SendReminderAsync_DeliversReminderToLoopbackSmtpServer()
    {
        await using var smtp = new LoopbackSmtpServer();
        var sender = CreateSender(smtp.Port);

        await sender.SendReminderAsync("customer@test.local", "Jan Kowalski", "Przypomnienie o zwrocie sprzętu");

        smtp.ReceivedPayloads.Should().ContainSingle();
        smtp.ReceivedPayloads.Single().Should().Contain("customer@test.local");
    }

    [Fact]
    public async Task ReminderSaysWhichShopWritesWhatToReturnAndWhere()
    {
        await using var smtp = new LoopbackSmtpServer();
        var about = new ReturnReminder("Narty <b>Test</b>", "ul. Stokowa 1, 34-500 Zakopane", "+48 600 100 200", "sklep@test.local",
            DateTime.UtcNow.AddHours(5), [("Kask testowy", 2)]);

        await CreateSender(smtp.Port).SendReminderAsync("customer@test.local", "Jan Kowalski", "Hej Jan Kowalski!\nCzekamy do 17.", about);
        await CreateSender(smtp.Port).SendReminderAsync("customer@test.local", "Jan Kowalski", "Oddaj sprzęt.", about with { EndUtc = DateTime.UtcNow.AddDays(-1) });
        await CreateSender(smtp.Port).SendReminderAsync("customer@test.local", "Jan Kowalski", "Cześć! Pamiętaj o nartach.", about with { Email = null });

        var mails = smtp.ReceivedPayloads.Select(Parse).ToList();
        var mail = mails.Single(m => m.Subject.StartsWith("Zwrot sprzętu", StringComparison.Ordinal) && m.ReplyTo.Count > 0);
        mail.Subject.Should().EndWith("Narty <b>Test</b>");
        mail.ReplyTo.Mailboxes.Single().Address.Should().Be("sklep@test.local");
        mail.HtmlBody.Should().Contain("Narty &lt;b&gt;Test&lt;/b&gt;").And.Contain("Kask testowy").And.Contain("ul. Stokowa 1, 34-500 Zakopane")
            .And.Contain("Czekamy do 17.").And.NotContain("Dzień dobry", "sklep sam się przywitał").And.NotContain("SportRental");
        mail.TextBody.Should().Contain("2 szt.").And.Contain("+48 600 100 200");
        mails.Single(m => m.HtmlBody.Contains("Pamiętaj o nartach")).HtmlBody.Should().NotContain("Dzień dobry");
        mails.Single(m => m.Subject.StartsWith("Sprzęt miał wrócić", StringComparison.Ordinal)).Should().Match<MimeMessage>(late =>
            late.Subject.StartsWith("Sprzęt miał wrócić") && late.HtmlBody.Contains("Dzień dobry, Jan Kowalski! Oddaj sprzęt."));
    }

    [Fact]
    public async Task AccountMailsKeepTheSecurityLinkIntact()
    {
        await using var smtp = new LoopbackSmtpServer();
        var sender = new IdentityNoOpEmailSender(CreateSender(smtp.Port));
        const string link = "https://rentspot.test/Account/ConfirmEmail?userId=1&code=a+b%2Fc&returnUrl=%2Fdashboard";

        await sender.SendConfirmationLinkAsync(new(), "owner@test.local", System.Text.Encodings.Web.HtmlEncoder.Default.Encode(link));
        await sender.SendPasswordResetLinkAsync(new(), "owner@test.local", System.Text.Encodings.Web.HtmlEncoder.Default.Encode(link));

        foreach (var mail in smtp.ReceivedPayloads.Select(Parse))
        {
            WebUtility.HtmlDecode(mail.HtmlBody).Should().Contain($"href=\"{link}\"").And.NotContain("SportRental");
            mail.TextBody.Should().Contain($"({link})");
            mail.Subject.Should().EndWith("RentSpot");
        }
        smtp.ReceivedPayloads.Should().HaveCount(2);
    }

    private static MimeMessage Parse(string payload) => MimeMessage.Load(new MemoryStream(Encoding.UTF8.GetBytes(payload)));

    [Theory]
    [InlineData("", "Jan Kowalski", "reminder")]
    [InlineData(null, "Jan Kowalski", "reminder")]
    [InlineData("test@test.com", "", "reminder")]
    [InlineData("test@test.com", null, "reminder")]
    [InlineData("test@test.com", "Jan Kowalski", "")]
    [InlineData("test@test.com", "Jan Kowalski", null)]
    public async Task SendReminderAsync_WithInvalidParameters_ShouldThrowArgumentException(
        string? email, string? customerName, string? reminderText)
    {
        var sender = CreateSender(12345);
        await sender.Invoking(x => x.SendReminderAsync(email!, customerName!, reminderText!))
            .Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public void HtmlToPlainText_PreservesAnchorHrefsAndStripsStyleAndScriptBlocks()
    {
        const string html = """
            <html>
            <head>
                <style>.btn { color: #C83645; font-weight: 700; }</style>
                <script>window.alert('ignore');</script>
            </head>
            <body>
                <h2>Potwierdzenie rezerwacji</h2>
                <p>Kliknij <a href="https://rentspot.test/confirm/tok-123">Potwierdź umowę</a> aby zaakceptować warunki.</p>
                <p>Bezpośredni adres: <a href="https://rentspot.test/guest-access">https://rentspot.test/guest-access</a></p>
            </body>
            </html>
            """;

        var plain = SmtpEmailSender.HtmlToPlainText(html);

        plain.Should().NotContain(".btn");
        plain.Should().NotContain("window.alert");
        plain.Should().Contain("Potwierdzenie rezerwacji");
        plain.Should().Contain("Potwierdź umowę (https://rentspot.test/confirm/tok-123)");
        plain.Should().Contain("Bezpośredni adres: https://rentspot.test/guest-access");
        plain.Should().NotContain("https://rentspot.test/guest-access (https://rentspot.test/guest-access)");
    }

    [Fact]
    public void HtmlToPlainText_KeepsTableCellsApart()
    {
        const string html = "<table><tr><td>Skrobak × 1</td><td>19,90 zł</td></tr><tr><td><strong>Razem:</strong></td> <td>96,90 zł</td></tr></table>";

        SmtpEmailSender.HtmlToPlainText(html).Should().Be("Skrobak × 1: 19,90 zł\nRazem: 96,90 zł");
    }

    private static SmtpEmailSender CreateSender(int port)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Email:Smtp:Host"] = "127.0.0.1",
                ["Email:Smtp:Port"] = port.ToString(),
                ["Email:Smtp:UseSsl"] = "false",
                ["Email:Smtp:SenderEmail"] = "noreply@sportrental.test",
                ["Email:Smtp:SenderName"] = "Sport Rental System"
            })
            .Build();

        return new SmtpEmailSender(config, NullLogger<SmtpEmailSender>.Instance);
    }

    private sealed class LoopbackSmtpServer : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _acceptLoop;

        public int Port { get; }
        public ConcurrentQueue<string> ReceivedPayloads { get; } = new();

        public LoopbackSmtpServer()
        {
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _acceptLoop = Task.Run(AcceptLoopAsync);
        }

        private async Task AcceptLoopAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(_cts.Token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }

                using (client)
                await using (var stream = client.GetStream())
                using (var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true))
                await using (var writer = new StreamWriter(stream, new UTF8Encoding(false), leaveOpen: true) { NewLine = "\r\n", AutoFlush = true })
                {
                    await writer.WriteLineAsync("220 127.0.0.1 ESMTP SportRentalLoopback");
                    var inData = false;
                    var dataBuilder = new StringBuilder();

                    while (await reader.ReadLineAsync() is { } line)
                    {
                        if (inData)
                        {
                            if (line == ".")
                            {
                                inData = false;
                                ReceivedPayloads.Enqueue(dataBuilder.ToString());
                                dataBuilder.Clear();
                                await writer.WriteLineAsync("250 2.0.0 OK");
                            }
                            else
                            {
                                dataBuilder.AppendLine(line);
                            }
                            continue;
                        }

                        if (line.StartsWith("EHLO", StringComparison.OrdinalIgnoreCase) ||
                            line.StartsWith("HELO", StringComparison.OrdinalIgnoreCase))
                        {
                            await writer.WriteLineAsync("250 127.0.0.1");
                        }
                        else if (line.StartsWith("MAIL FROM", StringComparison.OrdinalIgnoreCase) ||
                                 line.StartsWith("RCPT TO", StringComparison.OrdinalIgnoreCase) ||
                                 line.StartsWith("RSET", StringComparison.OrdinalIgnoreCase) ||
                                 line.StartsWith("NOOP", StringComparison.OrdinalIgnoreCase))
                        {
                            await writer.WriteLineAsync("250 OK");
                        }
                        else if (line.StartsWith("DATA", StringComparison.OrdinalIgnoreCase))
                        {
                            inData = true;
                            await writer.WriteLineAsync("354 End data with <CR><LF>.<CR><LF>");
                        }
                        else if (line.StartsWith("QUIT", StringComparison.OrdinalIgnoreCase))
                        {
                            await writer.WriteLineAsync("221 Bye");
                            break;
                        }
                        else
                        {
                            await writer.WriteLineAsync("250 OK");
                        }
                    }
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _cts.CancelAsync();
            _listener.Stop();
            try
            {
                await _acceptLoop;
            }
            catch
            {
                // Ignore shutdown races
            }
            _cts.Dispose();
        }
    }
}
