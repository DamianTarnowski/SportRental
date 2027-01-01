using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using SportRental.Admin.Payments;
using SportRental.Admin.Services;
using SportRental.Admin.Services.Concurrency;
using SportRental.Admin.Services.Contracts;
using SportRental.Admin.Services.Email;
using SportRental.Admin.Services.Invoices;
using SportRental.Admin.Services.Logging;
using SportRental.Admin.Services.Reports;
using SportRental.Admin.Services.Sales;
using SportRental.Admin.Services.Storage;
using SportRental.Admin.Services.Time;
using SportRental.Admin.Tests.Integration.Infrastructure;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;
using SportRental.Shared.Legal;
using SportRental.Shared.Models;

namespace SportRental.Admin.Tests.Integration;

[Collection("postgres")]
[Trait("Category", "KombajnIntegration")]
public sealed class GoodsSalesPostgresTests(PostgresFixture pg)
{
    private readonly Guid _shop = Guid.NewGuid();
    private readonly Guid _customer = Guid.NewGuid();
    private readonly Guid _skis = Guid.NewGuid();
    private readonly Guid _wax = Guid.NewGuid();
    private readonly Gateway _gateway = new();
    private readonly Inbox _inbox = new();

    [Fact]
    public async Task PaidRentalWithWaxKeepsTheDepositSeparateAndTakesStockOnce()
    {
        await SeedAsync(stock: 5);
        var session = await CheckoutAsync(Rental(), Sale(2));
        var service = Finalizer();

        var first = await service.PersistRentalsAsync(session.Id, "cs_1", "pi_1", 3_000 + 9_000, "pln", default);
        var again = await service.PersistRentalsAsync(session.Id, "cs_1", "pi_1", 3_000 + 9_000, "pln", default);

        first.Success.Should().BeTrue(first.Error);
        again.AlreadyExisted.Should().BeTrue();
        again.PurchaseIds.Should().Equal(first.PurchaseIds);
        await using var db = pg.CreateDbContext();
        var rental = await db.Rentals.SingleAsync();
        rental.TotalAmount.Should().Be(100m);
        rental.DepositAmount.Should().Be(30m);
        (await db.MarketplaceOrders.SingleAsync()).DepositAmount.Should().Be(30m);
        var order = await db.SaleOrders.Include(o => o.Lines).SingleAsync();
        order.RentalId.Should().Be(rental.Id);
        order.Status.Should().Be(SaleOrderStatus.Paid);
        order.TotalAmount.Should().Be(90m);
        order.BuyerName.Should().Be("Klient Testowy");
        order.Lines.Should().ContainSingle().Which.Should().Match<SaleOrderLine>(l => l.Quantity == 2 && l.UnitPrice == 45m && l.StockTaken);
        (await db.SaleProducts.SingleAsync()).StockQuantity.Should().Be(3);
    }

    [Fact]
    public async Task WaxSoldOutDuringPaymentReturnsItsPriceAndKeepsTheRental()
    {
        await SeedAsync(stock: 1);
        var session = await CheckoutAsync(Rental(), Sale(2));
        var result = await Finalizer().PersistRentalsAsync(session.Id, "cs_1", "pi_1", 12_000, "pln", default);
        var orders = Orders();

        await orders.FollowUpAsync(result.PurchaseIds, default);
        await orders.FollowUpAsync(result.PurchaseIds, default);

        await using var db = pg.CreateDbContext();
        (await db.Rentals.SingleAsync()).Status.Should().Be(RentalStatus.Confirmed);
        var order = await db.SaleOrders.SingleAsync();
        order.Status.Should().Be(SaleOrderStatus.Refunded);
        order.ClosedReason.Should().Be(SaleCheckout.SoldOutReason);
        order.PendingRefund.Should().BeNull();
        (await db.SaleProducts.SingleAsync()).StockQuantity.Should().Be(1);
        _gateway.Sent.Should().ContainSingle().Which.Should().Match<PendingRentalRefund>(r => r.Amount == 90m && r.PaymentId == "pi_1");
        _inbox.Sent.Should().ContainSingle().Which.Html.Should().Contain("90,00 zł").And.Contain("Rezerwacja sprzętu pozostaje bez zmian");
    }

    [Fact]
    public async Task WaxAloneShippedToTheCustomerCreatesNoRentalAndConfirmsOnce()
    {
        await SeedAsync(stock: 5);
        var session = await CheckoutAsync(null, Sale(1, new("Leśna 7", "34-500", "Zakopane"), 15m));

        var result = await Finalizer().PersistRentalsAsync(session.Id, "cs_1", "pi_1", 6_000, "pln", default);
        var orders = Orders();
        await Task.WhenAll(orders.FollowUpAsync(result.PurchaseIds, default), orders.FollowUpAsync(result.PurchaseIds, default));

        result.Success.Should().BeTrue(result.Error);
        result.RentalIds.Should().BeEmpty();
        await using var db = pg.CreateDbContext();
        (await db.Rentals.CountAsync()).Should().Be(0);
        (await db.MarketplaceOrders.CountAsync()).Should().Be(0);
        var order = await db.SaleOrders.SingleAsync();
        order.Delivery.Should().Be(SaleDelivery.Shipping);
        order.TotalAmount.Should().Be(60m);
        order.ShippingCity.Should().Be("Zakopane");
        _inbox.Sent.Select(m => m.To).Should().BeEquivalentTo("klient@example.test", "sklep@example.test");

        var shipped = await orders.AdvanceAsync(_shop, order.Id, new SaleStep.Ship("InPost", "602677123"));
        Assert.True(shipped is SaleDone { Order.Status: SaleOrderStatus.Shipped, Warning: null });
        _inbox.Sent.Last().Html.Should().Contain("602677123").And.Contain("InPost");
        Assert.True(await orders.AdvanceAsync(_shop, order.Id, new SaleStep.Ready()) is SaleRefused);
        Assert.True(await orders.AdvanceAsync(_shop, order.Id, new SaleStep.Complete()) is SaleDone { Order.Status: SaleOrderStatus.Completed });
    }

    [Fact]
    public async Task TwoPaymentsForTheLastPieceGiveItToExactlyOneCustomer()
    {
        await SeedAsync(stock: 1);
        var sessions = new[] { await CheckoutAsync(null, Sale(1)), await CheckoutAsync(null, Sale(1)) };

        await Task.WhenAll(sessions.Select((s, i) =>
            Finalizer().PersistRentalsAsync(s.Id, $"cs_{i}", $"pi_{i}", 4_500, "pln", default)));

        await using var db = pg.CreateDbContext();
        (await db.SaleOrders.Select(o => o.Status).ToListAsync()).Should().BeEquivalentTo([SaleOrderStatus.Paid, SaleOrderStatus.Cancelled]);
        (await db.SaleProducts.SingleAsync()).StockQuantity.Should().Be(0);
    }

    [Theory]
    [InlineData(3_000)]
    [InlineData(12_001)]
    public async Task PaymentThatDoesNotCoverRentalAndGoodsCreatesNothing(long paid)
    {
        await SeedAsync(stock: 5);
        var session = await CheckoutAsync(Rental(), Sale(2));
        var result = await Finalizer().PersistRentalsAsync(session.Id, "cs_1", "pi_1", paid, "pln", default);
        result.Success.Should().BeFalse();
        result.CanAutoRefund.Should().BeTrue();
        await using var db = pg.CreateDbContext();
        (await db.Rentals.CountAsync() + await db.SaleOrders.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task CancelledOrderRestocksOnceAndResumesAnUnconfirmedRefund()
    {
        await SeedAsync(stock: 5);
        var session = await CheckoutAsync(null, Sale(3));
        var id = (await Finalizer().PersistRentalsAsync(session.Id, "cs_1", "pi_1", 13_500, "pln", default)).PurchaseIds.Single();
        _gateway.Answer = new RefundAnswer.Waiting("re_1");
        var orders = Orders();

        var cancelled = await orders.CancelAsync(_shop, id, "Zwrot w ciągu 14 dni", restock: true);
        Assert.True(cancelled is SaleDone { Order.Status: SaleOrderStatus.Cancelled, Warning: not null });
        Assert.True(await orders.CancelAsync(_shop, id, "drugi raz", restock: true) is SaleRefused);
        Assert.True(await orders.ResumeRefundAsync(_shop, id) is SaleRefused);

        await using var db = pg.CreateDbContext();
        (await db.SaleProducts.AsNoTracking().SingleAsync()).StockQuantity.Should().Be(5);
        var waiting = await db.SaleOrders.SingleAsync();
        waiting.PendingRefund!.ProviderReference.Should().Be("re_1");
        waiting.PendingRefund = waiting.PendingRefund with { AttemptedAtUtc = DateTime.UtcNow.AddMinutes(-5) };
        await db.SaveChangesAsync();
        _gateway.Answer = new RefundAnswer.Approved("re_1");

        Assert.True(await orders.ResumeRefundAsync(_shop, id) is SaleDone { Order.Status: SaleOrderStatus.Refunded });
        Assert.True(await orders.ResumeRefundAsync(_shop, id) is SaleDone);
        _gateway.Sent.Should().HaveCount(2);
        _gateway.Sent.Select(r => r.OperationId).Distinct().Should().ContainSingle();
        _gateway.Sent.Should().OnlyContain(r => r.Amount == 135m);
    }

    [Fact]
    public async Task CounterSaleChargesShelfPriceAndRefusesMoreThanTheStock()
    {
        await SeedAsync(stock: 4);
        var rental = await BookingAsync();
        var orders = Orders();

        var sold = await orders.SellAsync(new(_shop, [new(_wax, 3)], "Cash", rental));
        Assert.True(sold is SaleDone { Order: { Status: SaleOrderStatus.Completed, TotalAmount: 135m, Source: SaleOrderSource.Counter } });
        Assert.True(await orders.SellAsync(new(_shop, [new(_wax, 2)], "Cash")) is SaleRefused);
        Assert.True(await orders.SellAsync(new(_shop, [new(_wax, 1)], "Bitcoin")) is SaleRefused);
        Assert.True(await orders.SellAsync(new(Guid.NewGuid(), [new(_wax, 1)], "Cash")) is SaleRefused);

        await using var db = pg.CreateDbContext();
        (await db.SaleProducts.SingleAsync()).StockQuantity.Should().Be(1);
        var order = await db.SaleOrders.SingleAsync();
        order.CustomerId.Should().Be(_customer);
        order.RentalId.Should().Be(rental);
        (await db.Rentals.SingleAsync()).TotalAmount.Should().Be(100m);
        // Gotówkę oddaje obsługa, więc operator płatności nie dostaje zlecenia.
        Assert.True(await orders.CancelAsync(_shop, order.Id, null, restock: false) is SaleDone { Order.Status: SaleOrderStatus.Refunded });
        _gateway.Sent.Should().BeEmpty();
        _inbox.Sent.Should().BeEmpty();
    }

    [Fact]
    public async Task PriceCheckReportsEveryReasonTheCartIsOutOfDate()
    {
        await SeedAsync(stock: 2);
        await using var db = pg.CreateDbContext();
        async Task<string> CodeAsync(CheckoutSaleRequest request) =>
            await SaleCatalog.PriceAsync(db, [request], default) is SaleProblem problem ? problem.Code : "ok";
        CheckoutSaleRequest Request(int quantity = 1, decimal price = 45m, CheckoutShipping? shipping = null, Guid? shop = null) =>
            new(shop ?? _shop, [new(_wax, quantity, price)], shipping);
        var address = new ShippingAddress("Leśna 7", "34500", "Zakopane");

        (await CodeAsync(Request())).Should().Be("ok");
        (await CodeAsync(Request(quantity: 3))).Should().Be(SaleCatalog.SoldOut);
        (await CodeAsync(Request(price: 44m))).Should().Be(CheckoutPriceChanged.Code);
        (await CodeAsync(Request(shop: Guid.NewGuid()))).Should().Be(SaleCatalog.Unavailable);
        (await CodeAsync(Request(shipping: new(address, 14m)))).Should().Be(CheckoutPriceChanged.Code);
        (await CodeAsync(Request(shipping: new(address with { PostalCode = "345" }, 15m)))).Should().Be(SaleCatalog.Invalid);
        var priced = await SaleCatalog.PriceAsync(db, [Request(2, shipping: new(address, 15m))], default);
        Assert.True(priced is SalePriced);
        var sale = priced is SalePriced ready ? ready.Sales.Single() : throw new InvalidOperationException();
        sale.TotalAmount.Should().Be(105m);
        sale.Address!.PostalCode.Should().Be("34-500");

        await db.Tenants.Where(t => t.Id == _shop).ExecuteUpdateAsync(s => s.SetProperty(t => t.SaleShippingPrice, (decimal?)null));
        (await CodeAsync(Request(shipping: new(address, 15m)))).Should().Be(SaleCatalog.NoShipping);
        (await SaleCatalog.ReadAsync(db, null, null, "swix", 10, default)).Items.Should().ContainSingle().Which.ShippingPrice.Should().BeNull();
        await db.SaleProducts.ExecuteUpdateAsync(s => s.SetProperty(p => p.IsActive, false));
        (await CodeAsync(Request())).Should().Be(SaleCatalog.Unavailable);
        (await SaleCatalog.ReadAsync(db, null, null, null, 10, default)).Total.Should().Be(0);
        await db.SaleProducts.ExecuteUpdateAsync(s => s.SetProperty(p => p.IsActive, true));
        await db.Tenants.Where(t => t.Id == _shop).ExecuteUpdateAsync(s => s.SetProperty(t => t.IsDemo, true));
        (await SaleCatalog.ReadAsync(db, _shop, [_wax], null, 10, default)).Total.Should().Be(0);
    }

    [Fact]
    public async Task EditingStockKeepsPiecesSoldWhileTheFormWasOpen()
    {
        await SeedAsync(stock: 10);
        var products = new SaleProducts(new Factory(pg), new ImageVariantService(Mock.Of<IFileStorage>(), NullLogger<ImageVariantService>.Instance),
            Mock.Of<IAuditLogger>(), NullLogger<SaleProducts>.Instance);
        var draft = SaleProductDraft.From((await products.ReadAsync(_shop, null, 1)).Items.Single());
        Assert.True(await Orders().SellAsync(new(_shop, [new(_wax, 4)], "Card")) is SaleDone);

        draft.Stock = 12;
        Assert.True(await products.SaveAsync(_shop, draft) is SaleProductSaved { Product.StockQuantity: 8 });
        var stale = draft with { Stock = 0, StockSeen = 12 };
        Assert.True(await products.SaveAsync(_shop, stale) is SaleRefused);
        Assert.True(await products.SaveAsync(Guid.NewGuid(), draft) is SaleRefused);
        Assert.True(await products.SaveAsync(_shop, draft with { Price = 0m }) is SaleRefused);

        Assert.True(await products.DeleteAsync(_shop, _wax) is SaleProductSaved);
        (await products.ReadAsync(_shop, null, 1)).Total.Should().Be(0);
        await using var db = pg.CreateDbContext();
        (await db.SaleOrderLines.CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task GoodsInvoiceSharesTheSeriesAndNamesEveryItemInKsef()
    {
        await SeedAsync(stock: 5);
        var rental = await BookingAsync();
        var session = await CheckoutAsync(null, Sale(2, new("Leśna 7", "34-500", "Zakopane"), 15m));
        var order = (await Finalizer().PersistRentalsAsync(session.Id, "cs_1", "pi_1", 10_500, "pln", default)).PurchaseIds.Single();
        var factory = new Factory(pg);
        var writer = new InvoiceService(factory, Mock.Of<IFileStorage>(), NullLogger<InvoiceService>.Instance);

        var first = await writer.CreateForRentalAsync(rental, _shop);
        var goods = await writer.CreateForSaleOrderAsync(order, _shop);
        (await writer.CreateForSaleOrderAsync(order, _shop)).Id.Should().Be(goods.Id);
        goods.Number[^4..].Should().Be("0002");
        first.Number[^4..].Should().Be("0001");
        goods.GrossAmount.Should().Be(105m);
        (goods.NetAmount + goods.VatAmount).Should().Be(105m);
        InvoiceService.BuildLineItemDescription(goods).Should().Contain("Swix PS7 (2 szt.)").And.Contain("Wysyłka");

        var exporter = new KsefInvoiceExportService(factory, TimeProvider.System);
        var (xml, _, _) = await exporter.GenerateKsefFa3XmlAsync(goods.Id, _shop);
        var document = XDocument.Parse(Encoding.UTF8.GetString(xml).TrimStart('\uFEFF'));
        XNamespace ns = KsefInvoiceExportService.KsefFa3Namespace;
        document.Descendants(ns + "P_7").Select(e => e.Value).Should().Equal("Swix PS7", "Wysyłka");
        Encoding.ASCII.GetString(await writer.GeneratePdfAsync(goods.Id, _shop), 0, 5).Should().Be("%PDF-");

        Assert.True(await Orders().CancelAsync(_shop, order, "Zwrot", restock: true) is SaleDone { Warning: not null });
        await using var db = pg.CreateDbContext();
        (await db.Invoices.SingleAsync(i => i.Id == goods.Id)).Status.Should().Be(InvoiceStatus.Cancelled);
        (await db.Invoices.SingleAsync(i => i.Id == first.Id)).Status.Should().NotBe(InvoiceStatus.Cancelled);
    }

    [Fact]
    public async Task BuyerWithoutARentalHasAnInvoiceAndIsVisibleOnlyToTheSellingShop()
    {
        await SeedAsync(stock: 5);
        var other = Guid.NewGuid();
        await using (var db = pg.CreateDbContext())
        {
            db.Tenants.Add(new Tenant { Id = other, Name = "Inny sklep" });
            await db.SaveChangesAsync();
            // Konto z publicznej strony nie należy do żadnego sklepu.
            await db.Customers.ExecuteUpdateAsync(s => s.SetProperty(c => c.TenantId, Guid.Empty));
        }
        var session = await CheckoutAsync(null, Sale(1));
        var order = (await Finalizer().PersistRentalsAsync(session.Id, "cs_1", "pi_1", 4_500, "pln", default)).PurchaseIds.Single();
        var factory = new Factory(pg);
        var writer = new InvoiceService(factory, Mock.Of<IFileStorage>(), NullLogger<InvoiceService>.Instance);

        var invoice = await writer.CreateForSaleOrderAsync(order, _shop);

        Encoding.ASCII.GetString(await writer.GeneratePdfAsync(invoice.Id, _shop), 0, 5).Should().Be("%PDF-");
        var exporter = new KsefInvoiceExportService(factory, TimeProvider.System);
        (await exporter.GenerateKsefFa3XmlAsync(invoice.Id, _shop)).InvoiceNumber.Should().Be(invoice.Number);
        await using var own = pg.CreateDbContext();
        own.RequireTenant(_shop);
        (await own.Customers.SingleAsync()).FullName.Should().Be("Klient Testowy");
        await using var foreign = pg.CreateDbContext();
        foreign.RequireTenant(other);
        (await foreign.Customers.AnyAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task ShopSeesTheContactOfABuyerButNotTheDocumentOrNotesFromElsewhere()
    {
        await SeedAsync(stock: 5);
        var home = Guid.NewGuid();
        await using (var db = pg.CreateDbContext())
        {
            db.Tenants.Add(new Tenant { Id = home, Name = "Inny sklep" });
            await db.SaveChangesAsync();
            await db.Customers.ExecuteUpdateAsync(s => s.SetProperty(c => c.TenantId, home).SetProperty(c => c.DocumentNumber, "ABC123456")
                .SetProperty(c => c.Notes, "Notatka innego sklepu").SetProperty(c => c.Tags, "vip").SetProperty(c => c.Address, "Domowa 5").SetProperty(c => c.PhoneNumber, "600100200"));
        }
        var session = await CheckoutAsync(null, Sale(1));
        await Finalizer().PersistRentalsAsync(session.Id, "cs_1", "pi_1", 4_500, "pln", default);
        var directory = new SportRental.Admin.Services.Search.CustomerDirectory(null, null);

        await using var selling = pg.CreateDbContext();
        var buyer = (await directory.ReadAsync(selling, _shop, 1)).Rows.Should().ContainSingle().Which;
        await using var file = new MemoryStream();
        await directory.WriteCsvAsync(selling, _shop, file);
        await using var owning = pg.CreateDbContext();
        var own = await directory.ReadAsync(owning, home, 1);

        buyer.PhoneNumber.Should().Be("600100200");
        (await new SportRental.Admin.Services.Search.CustomerDirectory("vip", null).ReadAsync(selling, _shop, 1)).Rows.Should().BeEmpty("etykietę nadał inny sklep");
        new[] { buyer.DocumentNumber, buyer.Notes, buyer.Tags, buyer.Address }.Should().OnlyContain(value => value == null);
        Encoding.UTF8.GetString(file.ToArray()).Should().Contain("600100200").And.NotContain("Domowa").And.NotContain("vip");
        own.Rows.Should().ContainSingle().Which.Notes.Should().Be("Notatka innego sklepu");
        own.Shared.Should().Contain(_customer, "po usunięciu klienta drugi sklep nie wystawiłby faktury");

        using var cache = new Microsoft.Extensions.Caching.Memory.MemoryCache(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions());
        var assistant = new SportRental.Admin.Services.Chat.WriteToolService(new Factory(pg), null!, Mock.Of<SportRental.Admin.Services.Sms.ISmsSender>(),
            Mock.Of<SportRental.Admin.Services.Logging.IAuditLogger>(), cache, NullLogger<SportRental.Admin.Services.Chat.WriteToolService>.Instance);
        foreach (var shop in new[] { _shop, home })
        {
            var answer = await assistant.UpdateCustomerNotesAsync(shop, _customer.ToString(), "Nowa notatka", "replace", confirm: false, actorUserId: null, actorName: null);
            answer.Should().Contain("shared_customer").And.NotContain("Notatka innego sklepu");
        }
    }

    [Fact]
    public async Task InvoiceWithoutTheSellersDataIsRefusedAndKeepsTheNumberFree()
    {
        await SeedAsync(stock: 5);
        var rental = await BookingAsync();
        var session = await CheckoutAsync(null, Sale(1));
        var order = (await Finalizer().PersistRentalsAsync(session.Id, "cs_1", "pi_1", 4_500, "pln", default)).PurchaseIds.Single();
        var writer = new InvoiceService(new Factory(pg), Mock.Of<IFileStorage>(), NullLogger<InvoiceService>.Instance);
        await using var db = pg.CreateDbContext();
        await db.CompanyInfos.ExecuteUpdateAsync(s => s.SetProperty(c => c.Address, (string?)null));

        foreach (var issue in new Func<Task>[] { () => writer.CreateForSaleOrderAsync(order, _shop), () => writer.CreateForRentalAsync(rental, _shop) })
            (await issue.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("NIP i adres firmy");
        (await db.Invoices.AnyAsync()).Should().BeFalse();

        await db.CompanyInfos.ExecuteUpdateAsync(s => s.SetProperty(c => c.Address, "Krupówki 1"));
        (await writer.CreateForSaleOrderAsync(order, _shop)).Number.Should().EndWith("/0001");
    }

    [Fact]
    public async Task SecondOpenFormChangesOnlyItsOwnFields()
    {
        await SeedAsync(stock: 10);
        var products = new SaleProducts(new Factory(pg), new ImageVariantService(Mock.Of<IFileStorage>(), NullLogger<ImageVariantService>.Instance),
            Mock.Of<IAuditLogger>(), NullLogger<SaleProducts>.Instance);
        var opened = (await products.ReadAsync(_shop, null, 1)).Items.Single();
        SaleProductDraft first = SaleProductDraft.From(opened), second = SaleProductDraft.From(opened);

        first.Price = 65m;
        first.IsActive = false;
        Assert.True(await products.SaveAsync(_shop, first) is SaleProductSaved);
        second.Producer = "Swix";
        Assert.True(await products.SaveAsync(_shop, second) is SaleProductSaved);

        (await products.ReadAsync(_shop, null, 1)).Items.Single()
            .Should().Match<SaleProduct>(p => p.Price == 65m && !p.IsActive && p.Producer == "Swix" && p.StockQuantity == 10);
    }

    [Theory]
    [InlineData("rekawice")]
    [InlineData("RĘKAWICE zolte")]
    [InlineData("żółte")]
    public async Task SearchWorksWithoutPolishLetters(string text)
    {
        await SeedAsync(stock: 5);
        await using var db = pg.CreateDbContext();
        await db.SaleProducts.ExecuteUpdateAsync(s => s.SetProperty(p => p.Name, "Rękawice żółte 100%"));

        (await SaleCatalog.ReadAsync(db, null, null, text, 10, default)).Total.Should().Be(1);
        (await SaleCatalog.ReadAsync(db, null, null, "100%", 10, default)).Total.Should().Be(1);
        (await SaleCatalog.ReadAsync(db, null, null, "100_", 10, default)).Total.Should().Be(0, "znak _ nie jest symbolem wieloznacznym");
        var hits = await new SportRental.Admin.Services.Search.SearchService(new Factory(pg)).SearchAsync(_shop, text);
        hits.Should().ContainSingle(h => h.Type == SportRental.Admin.Services.Search.SearchHitType.Goods);
    }

    [Fact]
    public async Task PaymentOfAnotherInstallationIsLeftAlone()
    {
        await SeedAsync(stock: 1);
        var session = await CheckoutAsync(null, Sale(1));
        var finalizer = Finalizer();
        Dictionary<string, string> For(params Guid[] shops) => new() { ["tenant_ids"] = string.Join(",", shops) };

        (await finalizer.BelongsElsewhereAsync(Guid.NewGuid(), For(Guid.NewGuid()), default)).Should().BeTrue();
        // Własna wpłata bez zamówienia dalej wraca do klienta automatycznie.
        (await finalizer.BelongsElsewhereAsync(Guid.NewGuid(), For(Guid.NewGuid(), _shop), default)).Should().BeFalse();
        (await finalizer.BelongsElsewhereAsync(Guid.NewGuid(), new Dictionary<string, string>(), default)).Should().BeFalse();
        (await finalizer.BelongsElsewhereAsync(session.Id, For(Guid.NewGuid()), default)).Should().BeFalse();
    }

    [Fact]
    public async Task ReportCountsGoodsApartFromRentalsAndSkipsReturns()
    {
        await SeedAsync(stock: 9);
        await BookingAsync();
        var orders = Orders();
        Assert.True(await orders.SellAsync(new(_shop, [new(_wax, 2)], "Cash")) is SaleDone);
        Assert.True(await orders.SellAsync(new(_shop, [new(_wax, 3)], "Card")) is SaleDone);
        var returned = (SaleDone)(await orders.SellAsync(new(_shop, [new(_wax, 4)], "Cash"))).Value!;
        Assert.True(await orders.CancelAsync(_shop, returned.Order.Id, "Zwrot", restock: true) is SaleDone);

        var today = PolishTimeZone.FromUtc(DateTime.UtcNow).Date;
        var report = await new TenantReportsService(new Factory(pg)).GenerateAsync(_shop, today, today);

        report.TotalRevenue.Should().Be(100m);
        report.GoodsOrders.Should().Be(2);
        report.GoodsRevenue.Should().Be(225m);
        report.TopGoods.Should().Equal(new TopGoodsReportRow("Swix PS7", 5, 225m));
    }

    [Fact]
    public async Task OneCartNeverHasTwoPayableSessions()
    {
        await SeedAsync(stock: 5);
        var factory = new Factory(pg);
        var one = Payload(null, Sale(1)) with { PurchaseId = Guid.NewGuid() };
        var two = one with { Sales = [Sale(2)] };
        var first = await OpenAsync(factory, one, "cs_one");
        (await CheckoutReservations.FindOutdatedAsync(factory, one, [], default)).Should().BeEmpty("ten sam koszyk wraca do swojej płatności");
        (await CheckoutReservations.FindOutdatedAsync(factory, two, [], default)).Should().ContainSingle().Which.StripeSessionId.Should().Be("cs_one");
        Assert.True(await CheckoutReservations.ClaimAsync(factory, two, [], null, default) is ReservationRefused);

        // Zamknięta pierwsza próba nie może przesłonić drugiej, która jest nadal otwarta.
        await CheckoutProviderState.EndUnpaidAsync(factory, "cs_one", CheckoutProviderState.Expired, default);
        var second = await OpenAsync(factory, two, "cs_two");
        second.Id.Should().NotBe(first.Id);
        Assert.True(await CheckoutReservations.ClaimAsync(factory, two, [], null, default) is CheckoutSession { StripeSessionId: "cs_two" });
        (await CheckoutReservations.FindOutdatedAsync(factory, one, [], default)).Should().ContainSingle().Which.StripeSessionId.Should().Be("cs_two");

        // Po zapłacie ten sam koszyk nie da się opłacić ponownie, także razem ze sprzętem.
        (await Finalizer().PersistRentalsAsync(second.Id, "cs_two", "pi_two", 9_000, "pln", default)).Success.Should().BeTrue();
        Assert.True(await CheckoutReservations.ClaimAsync(factory, two, [], null, default) is PurchaseSettled);
        Assert.True(await CheckoutReservations.ClaimAsync(factory, one, [], null, default) is PurchaseSettled);
        Assert.True(await CheckoutReservations.ClaimAsync(factory, one with { PurchaseId = Guid.NewGuid(), IdempotencyKey = "nowy-zakup" }, [], null, default) is CheckoutSession);
    }

    [Fact]
    public async Task CartWithALostProviderAnswerCanBePaidLater()
    {
        await SeedAsync(stock: 5);
        var factory = new Factory(pg);
        var payload = Payload(null, Sale(1)) with { PurchaseId = Guid.NewGuid() };
        var lost = await CheckoutReservations.ClaimAsync(factory, payload, [], null, default) is CheckoutSession claimed ? claimed : throw new InvalidOperationException();
        await using (var db = pg.CreateDbContext())
        {
            var session = await db.CheckoutSessions.SingleAsync();
            (session.CreatedAtUtc, session.ProviderAttemptAtUtc, session.ExpiresAtUtc) = (DateTime.UtcNow.AddMinutes(-41), DateTime.UtcNow.AddMinutes(-41), DateTime.UtcNow.AddMinutes(-1));
            await db.SaveChangesAsync();
        }

        Assert.True(await CheckoutReservations.ClaimAsync(factory, payload, [], null, default) is CheckoutSession fresh && fresh.Id != lost.Id);
    }

    [Fact]
    public async Task UnfinishedRefundIsCompletedWithoutAnyone()
    {
        await SeedAsync(stock: 1);
        var session = await CheckoutAsync(null, Sale(2));
        var result = await Finalizer().PersistRentalsAsync(session.Id, "cs_1", "pi_1", 9_000, "pln", default);
        var orders = Orders();
        _gateway.Answer = new RefundAnswer.Waiting("re_wait");
        await orders.FollowUpAsync(result.PurchaseIds, default);
        await using (var db = pg.CreateDbContext())
        {
            var order = await db.SaleOrders.SingleAsync();
            order.Status.Should().Be(SaleOrderStatus.Cancelled);
            // Operator potrzebuje 90 sekund, zanim wolno spytać go ponownie.
            order.PendingRefund = order.PendingRefund! with { AttemptedAtUtc = DateTime.UtcNow.AddMinutes(-10) };
            db.AiChanges.AddRange(
                new AiChange { Id = Guid.NewGuid(), TenantId = _shop, AtUtc = DateTime.UtcNow.AddDays(-31), Summary = "stara" },
                new AiChange { Id = Guid.NewGuid(), TenantId = _shop, AtUtc = DateTime.UtcNow.AddDays(-1), Summary = "nowa" });
            await db.SaveChangesAsync();
        }

        _gateway.Answer = new RefundAnswer.Approved("re_wait");
        var jobLock = new Mock<IPostgresJobLock>();
        jobLock.Setup(l => l.TryAcquireAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(Mock.Of<IAsyncDisposable>());
        await using var services = new ServiceCollection().AddSingleton(jobLock.Object).AddSingleton(orders).AddSingleton(Finalizer())
            .AddSingleton<IDbContextFactory<ApplicationDbContext>>(new Factory(pg)).BuildServiceProvider();
        using var upkeep = new SaleUpkeep(services.GetRequiredService<IServiceScopeFactory>(), NullLogger<SaleUpkeep>.Instance);
        await upkeep.RunOnceAsync(DateTime.UtcNow, default);
        _gateway.Sent.Should().ContainSingle("na odpowiedź operatora czekamy kilka minut");
        await upkeep.RunOnceAsync(DateTime.UtcNow.AddMinutes(6), default);

        await using (var db = pg.CreateDbContext())
        {
            (await db.SaleOrders.SingleAsync()).Status.Should().Be(SaleOrderStatus.Refunded);
            (await db.AiChanges.Select(c => c.Summary).ToListAsync()).Should().Equal("nowa");
        }
        _gateway.Sent.Should().HaveCount(2);
    }

    private static async Task<CheckoutSession> OpenAsync(Factory factory, CheckoutRentalPayload payload, string id)
    {
        var session = await CheckoutReservations.ClaimAsync(factory, payload, [], null, default) is CheckoutSession claimed ? claimed : throw new InvalidOperationException();
        await CheckoutProviderState.RecordAsync(factory, session.Id, new Stripe.Checkout.Session
        {
            Id = id, Url = $"https://checkout.example.test/{id}", Status = "open", PaymentStatus = "unpaid", ExpiresAt = DateTime.UtcNow.AddMinutes(35)
        });
        return session;
    }

    [Fact]
    public void PaymentWithoutGoodsKeepsThePayloadOfOlderSessions()
    {
        JsonSerializer.Serialize(Payload(Rental(), null)).Should().NotContain("Sales").And.NotContain("ChargeAmount").And.NotContain("PurchaseId");
        JsonSerializer.Serialize(Payload(Rental(), Sale(1))).Should().Contain("\"Sales\"").And.NotContain("TotalAmount\":45");
    }

    private SaleOrders Orders()
    {
        var factory = new Factory(pg);
        return new(factory, _gateway, new SaleMail(factory, _inbox, new ConfigurationBuilder().Build(), NullLogger<SaleMail>.Instance),
            Mock.Of<IAuditLogger>(), NullLogger<SaleOrders>.Instance);
    }

    private CheckoutFinalizationService Finalizer() => new(new Factory(pg), Mock.Of<IContractGenerator>(), Mock.Of<IRentalConfirmationService>(),
        _gateway, Options.Create(new StripeOptions()), NullLogger<CheckoutFinalizationService>.Instance);

    private async Task SeedAsync(int stock)
    {
        await pg.ResetDataAsync();
        await using var db = pg.CreateDbContext();
        db.Tenants.Add(new Tenant { Id = _shop, Name = "Narty i spółka", SaleShippingPrice = 15m });
        db.CompanyInfos.Add(new CompanyInfo { Id = Guid.NewGuid(), TenantId = _shop, Name = "Narty i spółka", Email = "sklep@example.test", NIP = "5260250274", Address = "Krupówki 1" });
        db.Customers.Add(new Customer { Id = _customer, TenantId = _shop, FullName = "Klient Testowy", Email = "klient@example.test" });
        db.Products.Add(new Product { Id = _skis, TenantId = _shop, Name = "Narty", Sku = "N1", DailyPrice = 100m, IsActive = true, Available = true, AvailableQuantity = 1 });
        db.SaleProducts.Add(new SaleProduct { Id = _wax, TenantId = _shop, Name = "Swix PS7", Category = "Woski", Price = 45m, StockQuantity = stock, IsActive = true });
        await db.SaveChangesAsync();
    }

    private async Task<Guid> BookingAsync()
    {
        await using var db = pg.CreateDbContext();
        var rental = new Rental
        {
            Id = Guid.NewGuid(), TenantId = _shop, CustomerId = _customer, Status = RentalStatus.Confirmed, TotalAmount = 100m, DepositAmount = 30m,
            StartDateUtc = DateTime.UtcNow.AddDays(1), EndDateUtc = DateTime.UtcNow.AddDays(2), CreatedAtUtc = DateTime.UtcNow,
            Items = [new RentalItem { Id = Guid.NewGuid(), ProductId = _skis, Quantity = 1, PricePerDay = 100m, Subtotal = 100m }]
        };
        db.Rentals.Add(rental);
        await db.SaveChangesAsync();
        return rental.Id;
    }

    private async Task<CheckoutSession> CheckoutAsync(CheckoutTenantPayload? rental, CheckoutSalePayload? sale)
    {
        var payload = Payload(rental, sale);
        await using var db = pg.CreateDbContext();
        var session = new CheckoutSession
        {
            Id = Guid.NewGuid(), IdempotencyKey = payload.IdempotencyKey, PayloadJson = JsonSerializer.Serialize(payload),
            CreatedAtUtc = DateTime.UtcNow, ExpiresAtUtc = DateTime.UtcNow.AddMinutes(30), LegalAcceptedAtUtc = DateTime.UtcNow,
            AcceptedTermsVersion = LegalDocumentVersions.Terms, AcknowledgedPrivacyVersion = LegalDocumentVersions.Privacy
        };
        db.CheckoutSessions.Add(session);
        await db.SaveChangesAsync();
        return session;
    }

    private CheckoutRentalPayload Payload(CheckoutTenantPayload? rental, CheckoutSalePayload? sale) => new()
    {
        SchemaVersion = 3,
        Customer = new() { CustomerId = _customer, FullName = "Klient Testowy", Email = "klient@example.test" },
        IdempotencyKey = $"goods-test-{Guid.NewGuid():N}",
        Tenants = rental is null ? [] : [rental],
        TotalAmount = rental?.TotalAmount ?? 0m,
        DepositAmount = rental?.DepositAmount ?? 0m,
        AcceptedTermsVersion = LegalDocumentVersions.Terms,
        AcknowledgedPrivacyVersion = LegalDocumentVersions.Privacy,
        Sales = sale is null ? null : [sale]
    };

    private CheckoutTenantPayload Rental()
    {
        var start = DateTime.UtcNow.Date.AddDays(3).AddHours(9);
        return new()
        {
            Sequence = 1, TenantId = _shop, TenantName = "Narty i spółka", StartDateUtc = start, EndDateUtc = start.AddDays(1),
            TotalAmount = 100m, DepositAmount = 30m, Items = [new() { ProductId = _skis, Quantity = 1, PricePerDay = 100m, Subtotal = 100m }]
        };
    }

    private CheckoutSalePayload Sale(int quantity, ShippingAddress? address = null, decimal shipping = 0m) => new()
    {
        TenantId = _shop, TenantName = "Narty i spółka", Address = address, ShippingAmount = shipping,
        Delivery = address is null ? SaleDelivery.Pickup : SaleDelivery.Shipping,
        Lines = [new(_wax, "Swix PS7", quantity, 45m)], ItemsAmount = 45m * quantity
    };

    private sealed class Factory(PostgresFixture pg) : IDbContextFactory<ApplicationDbContext>
    {
        // Bez zakresu, jak w aplikacji: zapomniany wybór wypożyczalni ma wywrócić test.
        public ApplicationDbContext CreateDbContext() => pg.CreateUnscopedDbContext();
        public Task<ApplicationDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) => Task.FromResult(CreateDbContext());
    }

    private sealed class Gateway : IPaymentGateway, ITrackedRentalRefunds
    {
        internal ConcurrentQueue<PendingRentalRefund> Sent { get; } = new();
        internal RefundAnswer Answer { get; set; } = new RefundAnswer.Approved("re_ok");

        public Task<RefundAnswer> SendOrCheckAsync(Guid tenant, PendingRentalRefund claim, bool firstAttempt, CancellationToken ct)
        {
            Sent.Enqueue(claim);
            return Task.FromResult(Answer);
        }

        public Task<PaymentIntentDto> CreatePaymentIntentAsync(Guid tenantId, decimal amount, decimal depositAmount, string currency,
            Dictionary<string, string>? metadata = null) => throw new NotSupportedException();
        public Task<PaymentIntentDto?> GetPaymentIntentAsync(Guid tenantId, string id) => throw new NotSupportedException();
        public Task<bool> CapturePaymentAsync(Guid tenantId, string id) => throw new NotSupportedException();
        public Task<bool> CancelPaymentAsync(Guid tenantId, string id) => throw new NotSupportedException();
        public Task<bool> RefundPaymentAsync(Guid tenantId, string id, decimal? amount = null, string? reason = null, string? idempotencyKey = null) =>
            throw new NotSupportedException();
    }

    private sealed class Inbox : IEmailSender
    {
        internal ConcurrentQueue<(string To, string Subject, string Html)> Sent { get; } = new();

        public Task SendEmailAsync(string email, string subject, string htmlMessage) => SendEmailAsync(email, subject, htmlMessage, null);
        public Task SendEmailAsync(string email, string subject, string htmlMessage, string? replyTo)
        {
            Sent.Enqueue((email, subject, htmlMessage));
            return Task.CompletedTask;
        }
        public Task SendEmailWithAttachmentAsync(string email, string subject, string htmlMessage, string? attachmentPath = null) =>
            throw new NotSupportedException();
        public Task SendRentalContractAsync(string email, string customerName, byte[] contractPdf) => throw new NotSupportedException();
        public Task SendReminderAsync(string email, string customerName, string reminderText, SportRental.Admin.Services.Email.ReturnReminder? about = null) => throw new NotSupportedException();
        public Task SendReturnThankYouAsync(string email, string customerName, string? reviewUrl, string? optOutUrl, string? companyName) =>
            throw new NotSupportedException();
    }
}
