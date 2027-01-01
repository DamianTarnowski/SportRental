using System.Collections.Concurrent;
using AwesomeAssertions;
using Bunit;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using MudBlazor.Services;
using SportRental.Admin.Components.Shared;
using SportRental.Admin.Payments;
using SportRental.Admin.Hubs;
using SportRental.Admin.Services;
using SportRental.Admin.Services.Contracts;
using SportRental.Admin.Services.Dashboard;
using SportRental.Admin.Services.Email;
using SportRental.Admin.Services.Logging;
using SportRental.Admin.Services.Rentals;
using SportRental.Admin.Services.Sms;
using SportRental.Admin.Tests.Integration.Infrastructure;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;
using SportRental.Shared.Identity;
using SportRental.Shared.Models;

namespace SportRental.Admin.Tests.Integration;

/// <summary>Maile do sklepu o rezerwacjach z internetu i lista „Pierwsze kroki” na pulpicie.</summary>
[Collection("postgres")]
[Trait("Category", "KombajnIntegration")]
public sealed class ShopAlertsPostgresTests(PostgresFixture pg)
{
    private readonly Guid _shop = Guid.NewGuid();
    private readonly Guid _customer = Guid.NewGuid();
    private readonly Guid _skis = Guid.NewGuid();
    private readonly Inbox _inbox = new();

    [Fact]
    public async Task ShopLearnsAboutAnOnlineBookingExactlyOnce()
    {
        await SeedAsync();
        var rental = await BookAsync(r => { Deposit(r); r.Notes = "Buty 27,5 <b>"; });

        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Mail().BookedAsync(rental)));
        await Mail().BookedAsync(rental);

        var mail = _inbox.Sent.Should().ContainSingle().Which;
        mail.To.Should().Be("sklep@example.test");
        mail.ReplyTo.Should().Be("klient@example.test");
        mail.Subject.Should().StartWith("Nowa rezerwacja na ").And.EndWith(": Klient Testowy");
        mail.Html.Should().Contain("600700800").And.Contain("Narty").And.Contain("2 szt.")
            .And.Contain("Depozyt wpłacony przez internet").And.Contain("Buty 27,5 &lt;b&gt;")
            .And.Contain($"https://sklep.example.test/admin/rentals?highlight={rental}");
        await using var db = pg.CreateDbContext();
        (await db.Rentals.SingleAsync()).ShopNotifiedAtUtc.Should().NotBeNull();
    }

    [Fact]
    public async Task FailedBookingMailIsSentAgainNextTime()
    {
        await SeedAsync();
        var rental = await BookAsync();
        _inbox.Broken = true;
        await Mail().BookedAsync(rental);
        await using (var db = pg.CreateDbContext())
            (await db.Rentals.SingleAsync()).ShopNotifiedAtUtc.Should().BeNull();

        _inbox.Broken = false;
        await Mail().BookedAsync(rental);

        _inbox.Sent.Should().ContainSingle();
    }

    [Fact]
    public async Task DemoShopAndCounterRentalsNeverGetABookingMail()
    {
        await SeedAsync(demo: true);
        await Mail().BookedAsync(await BookAsync());
        _inbox.Sent.Should().BeEmpty();

        await SeedAsync();
        await Mail().BookedAsync(await BookAsync(r => r.Source = RentalSource.InStore));
        _inbox.Sent.Should().BeEmpty();
    }

    [Fact]
    public async Task BookingMailFallsBackToTheOwnerAccount()
    {
        await SeedAsync(companyEmail: null);
        await using (var db = pg.CreateDbContext())
        {
            foreach (var (email, role) in new[] { ("a-pracownik@example.test", RoleNames.Employee), ("szef@example.test", RoleNames.Owner) })
            {
                var user = new ApplicationUser { Id = Guid.NewGuid(), UserName = email, Email = email, TenantId = _shop };
                db.Users.Add(user);
                db.TenantUsers.Add(new TenantUser { Id = Guid.NewGuid(), TenantId = _shop, UserId = user.Id, Role = role });
            }
            await db.SaveChangesAsync();
        }

        await Mail().BookedAsync(await BookAsync());

        _inbox.Sent.Should().ContainSingle().Which.To.Should().Be("szef@example.test");
    }

    [Theory]
    [InlineData(false, 2, "sklep@example.test klient@example.test")]
    [InlineData(true, 2, "klient@example.test")]
    [InlineData(true, -5, "")]
    public async Task CancellationReachesEveryoneWhoDidNotMakeIt(bool byStaff, int returnInDays, string recipients)
    {
        await SeedAsync();
        var rental = await BookAsync(r => r.EndDateUtc = DateTime.UtcNow.AddDays(returnInDays));
        var lifecycle = Lifecycle(Mock.Of<IPaymentGateway>());
        var command = new RentalCancelCommand(rental, byStaff ? null : _customer, byStaff, false, byStaff ? _shop : Guid.Empty, Reason: "sprzęt w naprawie.");

        (await lifecycle.CancelRentalAsync(command)).Succeeded.Should().BeTrue();
        (await lifecycle.CancelRentalAsync(command)).AlreadyProcessed.Should().BeTrue();

        string.Join(' ', _inbox.Sent.Select(mail => mail.To)).Should().Be(recipients);
        if (_inbox.Sent.FirstOrDefault(mail => mail.To.StartsWith("sklep")) is { } shop)
            shop.Should().Match<Message>(m => m.Subject.StartsWith("Anulowana rezerwacja na ") && m.ReplyTo == "klient@example.test" && !m.Html.Contains("Do zapłaty"));
        if (_inbox.Sent.FirstOrDefault(mail => mail.To.StartsWith("klient")) is { } customer)
            customer.Should().Match<Message>(m => m.ReplyTo == "sklep@example.test" && m.Html.Contains("sprzęt w naprawie.") == byStaff
                && !m.Html.Contains("naprawie..") && !m.Html.Contains("Zwracamy depozyt"));
    }

    [Fact]
    public async Task ResumedRefundKeepsWhoCancelledAndWhy()
    {
        foreach (var byShop in new[] { true, false })
        {
            await SeedAsync();
            _inbox.Sent.Clear();
            var rental = await BookAsync(Deposit);
            var bank = new Bank(new RefundAnswer.Waiting(null));
            var lifecycle = Lifecycle(bank);
            var first = await lifecycle.CancelRentalAsync(new(rental, byShop ? null : _customer, byShop, false, byShop ? _shop : Guid.Empty, Reason: byShop ? "kijki w naprawie" : null));
            first.ErrorKind.Should().Be(RentalOperationErrorKind.PaymentGatewayFailure);
            _inbox.Sent.Should().BeEmpty();

            await using (var db = pg.CreateDbContext())
            {
                var waiting = await db.Rentals.SingleAsync();
                waiting.PendingRefund = waiting.PendingRefund! with { AttemptedAtUtc = DateTime.UtcNow.AddMinutes(-2) };
                await db.SaveChangesAsync();
                bank.Answer = new RefundAnswer.Approved("re_test");
                (await lifecycle.ResumeRefundAsync(new(_shop, rental, waiting.PendingRefund.AttemptId))).Succeeded.Should().BeTrue();
            }

            _inbox.Sent.Select(mail => mail.To).Should().Equal(byShop ? new[] { "klient@example.test" } : new[] { "sklep@example.test", "klient@example.test" });
            _inbox.Sent.Last().Html.Should().Contain("Zwracamy depozyt").And.Contain(byShop ? "kijki w naprawie" : "Zgodnie z Twoją prośbą");
        }
    }

    [Fact]
    public async Task IssuedEquipmentAndHeldDepositsStopTheShopFromLosingTheBooking()
    {
        await SeedAsync();
        var rental = await BookAsync(Deposit);
        var bank = new Bank(new RefundAnswer.Approved("re_test"));
        var lifecycle = Lifecycle(bank);

        var deleted = await lifecycle.DeleteRentalAsync(new(_shop, rental));
        deleted.ErrorMessage.Should().Contain("Najpierw anuluj rezerwację");

        await using (var db = pg.CreateDbContext())
            await db.Rentals.ExecuteUpdateAsync(set => set.SetProperty(r => r.Status, RentalStatus.Active).SetProperty(r => r.IssuedAtUtc, DateTime.UtcNow));
        var cancelled = await lifecycle.CancelRentalAsync(new(rental, null, true, false, _shop, BeforePickup: true));

        cancelled.ErrorKind.Should().Be(RentalOperationErrorKind.Conflict);
        bank.Calls.Should().Be(0);
        _inbox.Sent.Should().BeEmpty();
    }

    [Fact]
    public async Task MailsMissedByARestartAreSentInTheBackground()
    {
        await SeedAsync();
        var contracts = new Mock<IContractGenerator>();
        var finalizer = new CheckoutFinalizationService(new Factory(pg), contracts.Object, Mock.Of<IRentalConfirmationService>(), Mock.Of<IPaymentGateway>(),
            Options.Create(new StripeOptions()), NullLogger<CheckoutFinalizationService>.Instance, bookingMail: Mail());
        var missed = await BookAsync(r => r.CreatedAtUtc = DateTime.UtcNow.AddMinutes(-10));
        await BookAsync(r => r.CreatedAtUtc = DateTime.UtcNow.AddMinutes(-1));
        await BookAsync(r => (r.CreatedAtUtc, r.Status) = (DateTime.UtcNow.AddMinutes(-10), RentalStatus.Cancelled));

        await finalizer.SendMissedAsync(DateTime.UtcNow, default);
        await finalizer.SendMissedAsync(DateTime.UtcNow, default);

        _inbox.Sent.Should().ContainSingle().Which.Html.Should().Contain($"highlight={missed}");
        contracts.Verify(c => c.SendRentalConfirmationEmailAsync(It.Is<Rental>(r => r.Id == missed), It.IsAny<IEnumerable<RentalItem>>(), It.IsAny<Customer>(),
            It.IsAny<IEnumerable<Product>>(), It.IsAny<CompanyInfo?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task DepositReturnedEarlierIsNotPromisedAgain()
    {
        await SeedAsync();
        var rental = await BookAsync(r => r.PaymentStatus = "DepositRefunded");

        (await Lifecycle(Mock.Of<IPaymentGateway>()).CancelRentalAsync(new(rental, null, true, false, _shop))).Succeeded.Should().BeTrue();
        await Mail().BookedAsync(rental);

        _inbox.Sent.Should().ContainSingle().Which.Html.Should().NotContain("Zwracamy depozyt");
    }

    [Fact]
    public async Task SetupListShowsOnlyWhatIsMissingAndCanBeHidden()
    {
        await SeedAsync();
        await using (var db = pg.CreateDbContext())
        {
            db.SaleProducts.Add(new SaleProduct { Id = Guid.NewGuid(), TenantId = _shop, Name = "Wosk", Price = 45m, StockQuantity = 0, IsActive = true });
            (await db.CompanyInfos.SingleAsync()).EmailReminderText = "sklep@example.test";
            await db.SaveChangesAsync();
        }
        var setup = Setup("sk_test_x");

        var list = await setup.ReadAsync(_shop);

        list.Should().NotBeNull();
        list!.TrialPayments.Should().BeTrue();
        list.Steps.Where(step => step.Done).Select(step => step.Key).Should().Equal("company", "gear");
        list.Steps.Where(step => !step.Done).Select(step => step.Key).Should().Equal("hours", "goods", "reminders", "visibility");

        await setup.HideAsync(_shop, hidden: true);
        (await setup.ReadAsync(_shop)).Should().BeNull();
        await setup.HideAsync(_shop, hidden: false);
        (await setup.ReadAsync(_shop)).Should().NotBeNull();
    }

    [Fact]
    public async Task SetupListDisappearsWhenTheShopIsReady()
    {
        await SeedAsync();
        await using (var db = pg.CreateDbContext())
        {
            db.BusinessHoursSchedules.Add(new BusinessHoursSchedule
            {
                Id = Guid.NewGuid(), TenantId = _shop,
                Days = [new BusinessHoursDay { Id = Guid.NewGuid(), DayOfWeek = DayOfWeek.Monday, OpenFrom = new(9, 0), OpenTo = new(17, 0) }]
            });
            (await db.Tenants.SingleAsync()).SearchVisible = false;
            await db.SaveChangesAsync();
        }

        (await Setup("sk_live_x").ReadAsync(_shop)).Should().BeNull();
    }

    [Fact]
    public async Task OwnerSeesTheMissingStepsAndCanHideThem()
    {
        await SeedAsync();
        await using var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        ctx.Services.AddMudServices();
        var setup = Setup("sk_test_x");
        ctx.Services.AddSingleton(setup);
        var card = ctx.Render<SetupSteps>(p => p.Add(s => s.TenantId, _shop).Add(s => s.List, setup.ReadAsync(_shop).GetAwaiter().GetResult()));

        card.Find("[data-testid=setup-count]").TextContent.Should().Be("Gotowe: 2 z 4");
        card.FindAll("li a").Select(link => link.GetAttribute("href")).Should().Equal("/admin/business-hours", "/admin/visibility");
        card.FindAll("[data-testid=setup-trial]").Should().ContainSingle();

        await card.Find("[data-testid=setup-hide]").ClickAsync(new());

        card.Markup.Trim().Should().BeEmpty();
        (await setup.ReadAsync(_shop)).Should().BeNull();
    }

    [Fact]
    public async Task ReturnedEquipmentEarnsAThankYouMailAndTheSmsTheShopSwitchedOn()
    {
        await SeedAsync();
        var id = await BookAsync(r => r.Status = RentalStatus.Completed);
        var sms = new Mock<ISmsSender>();
        var thanks = new ReturnThanks(new Factory(pg), _inbox, sms.Object, Mock.Of<IReviewSurveyTokenService>(s => s.Generate(id) == "abc"),
            new EphemeralDataProtectionProvider(), new ConfigurationBuilder().Build(), NullLogger<ReturnThanks>.Instance);
        await using var db = pg.CreateDbContext();
        var rental = await db.Rentals.Include(r => r.Customer).Include(r => r.Items).SingleAsync();

        await thanks.SendAsync(_shop, rental, "https://sklep.example.test/", DateTime.UtcNow);

        _inbox.Sent.Should().ContainSingle().Which.Should().Be(new Message("klient@example.test", "Narty i spółka", $"https://sklep.example.test/ankieta/{id}?t=abc", null));
        sms.VerifyNoOtherCalls();
        await db.Entry(rental).ReloadAsync();
        rental.ReviewRequestCount.Should().Be(1);

        await db.CompanyInfos.ExecuteUpdateAsync(set => set.SetProperty(c => c.SmsThanksEnabled, true).SetProperty(c => c.SmsThanksText, "Dzieki {imie}! {firma}"));
        _inbox.Broken = true;
        await thanks.SendAsync(_shop, rental, "https://sklep.example.test/", DateTime.UtcNow);

        sms.Verify(s => s.SendThanksMessageAsync("600700800", "Klient Testowy", "Dzieki Klient Testowy! Narty i spółka", It.IsAny<CancellationToken>()), Times.Once);
    }

    private static void Deposit(Rental rental) =>
        (rental.DepositPaidAtUtc, rental.PaymentStatus, rental.PaymentIntentId) = (DateTime.UtcNow, "DepositPaid", "pi_test");

    private RentalLifecycleService Lifecycle(IPaymentGateway bank) => new(new Factory(pg), bank, Mock.Of<ICustomerTrustCalculator>(),
        Mock.Of<IAuditLogger>(), Mock.Of<IRentalNotificationService>(), NullLogger<RentalLifecycleService>.Instance, bookingMail: Mail());

    private ShopSetup Setup(string key) => new(new Factory(pg), Options.Create(new StripeOptions { SecretKey = key }));

    private BookingMail Mail() => new(new Factory(pg), _inbox,
        new ConfigurationBuilder().AddInMemoryCollection([new("Admin:PublicBaseUrl", "https://sklep.example.test")]).Build(), NullLogger<BookingMail>.Instance);

    private async Task SeedAsync(bool demo = false, string? companyEmail = "sklep@example.test")
    {
        await pg.ResetDataAsync();
        await using var db = pg.CreateDbContext();
        db.Tenants.Add(new Tenant { Id = _shop, Name = "Narty i spółka", IsDemo = demo });
        db.CompanyInfos.Add(new CompanyInfo
        {
            Id = Guid.NewGuid(), TenantId = _shop, Name = "Narty i spółka", Email = companyEmail, NIP = "5260250274",
            Address = "Krupówki 1", City = "Zakopane", PhoneNumber = "500600700"
        });
        db.Customers.Add(new Customer { Id = _customer, TenantId = _shop, FullName = "Klient Testowy", Email = "klient@example.test", PhoneNumber = "600700800" });
        db.Products.Add(new Product { Id = _skis, TenantId = _shop, Name = "Narty", Sku = "N1", DailyPrice = 100m, IsActive = true, Available = true, AvailableQuantity = 2 });
        await db.SaveChangesAsync();
    }

    private async Task<Guid> BookAsync(Action<Rental>? change = null)
    {
        await using var db = pg.CreateDbContext();
        var rental = new Rental
        {
            Id = Guid.NewGuid(), TenantId = _shop, CustomerId = _customer, Status = RentalStatus.Confirmed, TotalAmount = 200m, DepositAmount = 30m,
            StartDateUtc = DateTime.UtcNow.AddDays(1), EndDateUtc = DateTime.UtcNow.AddDays(2), CreatedAtUtc = DateTime.UtcNow,
            Items = [new RentalItem { Id = Guid.NewGuid(), ProductId = _skis, Quantity = 2, PricePerDay = 100m, Subtotal = 200m }]
        };
        change?.Invoke(rental);
        db.Rentals.Add(rental);
        await db.SaveChangesAsync();
        return rental.Id;
    }

    private sealed class Factory(PostgresFixture pg) : IDbContextFactory<ApplicationDbContext>
    {
        public ApplicationDbContext CreateDbContext() => pg.CreateUnscopedDbContext();
        public Task<ApplicationDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) => Task.FromResult(CreateDbContext());
    }

    private sealed class Bank(RefundAnswer answer) : IPaymentGateway, ITrackedRentalRefunds
    {
        internal RefundAnswer Answer { get; set; } = answer;
        internal int Calls { get; private set; }

        public Task<RefundAnswer> SendOrCheckAsync(Guid tenant, PendingRentalRefund claim, bool firstAttempt, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(Answer);
        }

        public Task<PaymentIntentDto> CreatePaymentIntentAsync(Guid tenantId, decimal amount, decimal depositAmount, string currency, Dictionary<string, string>? metadata = null) => throw new NotSupportedException();
        public Task<PaymentIntentDto?> GetPaymentIntentAsync(Guid tenantId, string id) => throw new NotSupportedException();
        public Task<bool> CapturePaymentAsync(Guid tenantId, string id) => throw new NotSupportedException();
        public Task<bool> CancelPaymentAsync(Guid tenantId, string id) => throw new NotSupportedException();
        public Task<bool> RefundPaymentAsync(Guid tenantId, string id, decimal? amount = null, string? reason = null, string? idempotencyKey = null) => throw new NotSupportedException();
    }

    private sealed record Message(string To, string Subject, string Html, string? ReplyTo);

    private sealed class Inbox : IEmailSender
    {
        internal ConcurrentQueue<Message> Sent { get; } = new();
        internal bool Broken { get; set; }

        public Task SendEmailAsync(string email, string subject, string htmlMessage) => SendEmailAsync(email, subject, htmlMessage, null);
        public Task SendEmailAsync(string email, string subject, string htmlMessage, string? replyTo)
        {
            if (Broken)
                throw new IOException("Serwer poczty nie odpowiada.");
            Sent.Enqueue(new(email, subject, htmlMessage, replyTo));
            return Task.CompletedTask;
        }
        public Task SendEmailWithAttachmentAsync(string email, string subject, string htmlMessage, string? attachmentPath = null) => throw new NotSupportedException();
        public Task SendRentalContractAsync(string email, string customerName, byte[] contractPdf) => throw new NotSupportedException();
        public Task SendReminderAsync(string email, string customerName, string reminderText, SportRental.Admin.Services.Email.ReturnReminder? about = null) => throw new NotSupportedException();
        public Task SendReturnThankYouAsync(string email, string customerName, string? reviewUrl, string? optOutUrl, string? companyName) => SendEmailAsync(email, companyName!, reviewUrl!);
    }
}
