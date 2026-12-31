using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using SportRental.Admin.Services.Ai;
using SportRental.Admin.Services.Chat;
using SportRental.Admin.Services.Logging;
using SportRental.Admin.Services.Rentals;
using SportRental.Admin.Services.Sales;
using SportRental.Admin.Services.Sms;
using SportRental.Admin.Services.Storage;
using SportRental.Admin.Tests.Integration.Infrastructure;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;

namespace SportRental.Admin.Tests.Integration;

/// <summary>Zapisy asystenta: propozycja, zgoda przyciskiem, zapis i cofnięcie na prawdziwej bazie.</summary>
[Collection("postgres")]
[Trait("Category", "KombajnIntegration")]
public sealed class AiGoodsPostgresTests(PostgresFixture pg)
{
    private readonly Guid _shop = Guid.NewGuid();
    private readonly Guid _customer = Guid.NewGuid();
    private readonly Guid _wax = Guid.NewGuid();
    private readonly AiActor _owner = new(Guid.NewGuid(), "sklep@example.test");
    private readonly MemoryCache _cache = new(new MemoryCacheOptions());

    [Fact]
    public async Task NewGoodsAreSavedOnlyAfterTheButtonAndUndoRemovesThem()
    {
        await SeedAsync();
        var chat = Chat();

        var preview = await chat.HandleAsync("add_goods", """{"name":"Skrobak Toko","price":29.9,"stock":4,"confirm":true}""", Turn("1"));

        // Model nie zatwierdzi sam siebie: pierwsze wywołanie zawsze pokazuje propozycję.
        Json(preview).GetProperty("awaiting_confirmation").GetBoolean().Should().BeTrue();
        chat.PendingProposal(Turn("1"))!.Summary.Should().Be("Nowy towar: Skrobak Toko, 29,90 zł, 4 szt., ukryty przed klientami");
        await using (var db = pg.CreateDbContext())
            (await db.SaleProducts.CountAsync()).Should().Be(1);

        (await chat.ConfirmProposalAsync(Turn("2"))).Should().Be("Zapisane.");
        (await chat.ConfirmProposalAsync(Turn("3"))).Should().StartWith("Ta propozycja wygasła");

        AiChange change;
        await using (var db = pg.CreateDbContext())
        {
            var scraper = await db.SaleProducts.SingleAsync(p => p.Id != _wax);
            (scraper.Name, scraper.Price, scraper.StockQuantity, scraper.IsActive).Should().Be(("Skrobak Toko", 29.90m, 4, false));
            change = await db.AiChanges.SingleAsync();
        }

        (await Changes().UndoAsync(_shop, change.Id, _owner)).Value.Should().BeOfType<AiUndone>();
        (await Changes().UndoAsync(_shop, change.Id, _owner)).Value.Should().BeOfType<AiUndoRefused>();
        await using (var db = pg.CreateDbContext())
            (await db.SaleProducts.SingleAsync(p => p.Id != _wax)).IsDeleted.Should().BeTrue();
    }

    [Fact]
    public async Task DiscardedOrForeignProposalCannotBeSaved()
    {
        await SeedAsync();
        var chat = Chat();
        await chat.HandleAsync("change_goods", """{"goods":"wosków Swixa","price":50}""", Turn("1"));

        (await chat.ConfirmProposalAsync(Turn("2", Guid.NewGuid()))).Should().StartWith("Ta propozycja wygasła");
        chat.DiscardProposal(Turn("2"));

        (await chat.ConfirmProposalAsync(Turn("2"))).Should().StartWith("Ta propozycja wygasła");
        await using var db = pg.CreateDbContext();
        (await db.SaleProducts.SingleAsync()).Price.Should().Be(45m);
        (await db.AiChanges.AnyAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task GoodsChangedAfterThePreviewNeedANewDecision()
    {
        await SeedAsync();
        var chat = Chat();
        await chat.HandleAsync("change_goods", """{"goods":"Swix PS7","stock":20}""", Turn("1"));
        await SetAsync(p => p.StockQuantity = 3);

        (await chat.ConfirmProposalAsync(Turn("2"))).Should().StartWith("Dane zmieniły się w międzyczasie");
        chat.PendingProposal(Turn("2"))!.Summary.Should().Be("Swix PS7: stan 3 → 20 szt.");
        (await chat.ConfirmProposalAsync(Turn("3"))).Should().Be("Zapisane.");

        await using var db = pg.CreateDbContext();
        (await db.SaleProducts.SingleAsync()).StockQuantity.Should().Be(20);
    }

    [Fact]
    public async Task UndoKeepsLaterSalesAndLaterManualPrices()
    {
        await SeedAsync(AiWriteMode.AutoExecute);
        var chat = Chat();
        var saved = await chat.HandleAsync("change_goods", """{"goods":"Swix PS7","stock_change":10,"price":49}""", Turn("1"));
        Json(saved).GetProperty("saved").GetBoolean().Should().BeTrue();
        var change = (await Changes().ReadRecentAsync(_shop, 5)).Single();

        await SetAsync(p => (p.StockQuantity, p.Price) = (13, 55m));
        (await Changes().UndoAsync(_shop, change.Id, _owner)).Value.Should().BeOfType<AiUndoRefused>()
            .Which.Message.Should().Be("Cena towaru „Swix PS7” zmieniła się później. Popraw ją ręcznie.");

        await SetAsync(p => p.Price = 49m);
        (await Changes().UndoAsync(_shop, change.Id, _owner)).Value.Should().BeOfType<AiUndone>();

        // Było 5, asystent dodał 10, sprzedano 2.
        await using var db = pg.CreateDbContext();
        var wax = await db.SaleProducts.SingleAsync();
        (wax.StockQuantity, wax.Price).Should().Be((3, 45m));
    }

    [Fact]
    public async Task CustomerNotesReturnToTheirPreviousText()
    {
        await SeedAsync();
        var chat = Chat();
        await chat.HandleAsync("update_customer_notes", """{"customer_id_or_email":"klient@example.test","notes":"Rozmiar buta 43"}""", Turn("1"));
        (await chat.ConfirmProposalAsync(Turn("2"))).Should().Be("Zapisane.");
        await using (var db = pg.CreateDbContext())
            (await db.Customers.SingleAsync()).Notes.Should().Contain("Stały klient").And.Contain("Rozmiar buta 43");

        var change = (await Changes().ReadRecentAsync(_shop, 5)).Single();
        (await Changes().UndoAsync(_shop, change.Id, _owner)).Value.Should().BeOfType<AiUndone>();

        await using (var db = pg.CreateDbContext())
            (await db.Customers.SingleAsync()).Notes.Should().Be("Stały klient");
    }

    [Theory]
    [InlineData("add_goods", """{"name":"Skrobak Toko","price":29.9,"stock":4}""")]
    [InlineData("change_goods", """{"goods":"Swix PS7","visible":false}""")]
    [InlineData("update_customer_notes", """{"customer_id_or_email":"klient@example.test","notes":"Rozmiar buta 43"}""")]
    public async Task OwnPreviewIsNotTakenForAnAttackOnTheAssistant(string tool, string arguments)
    {
        await SeedAsync();
        var preview = await Chat().HandleAsync(tool, arguments, Turn("1"));

        Json(preview).GetProperty("awaiting_confirmation").GetBoolean().Should().BeTrue();
        (await new SportRentalHeuristicInjectionGuard().CheckAsync(preview)).Should().Be(0);
    }

    [Fact]
    public async Task InvoiceIsSavedWholeOrNotAtAll()
    {
        await SeedAsync();
        SaleProductDraft wax;
        await using (var db = pg.CreateDbContext())
            wax = SaleProductDraft.From(await db.SaleProducts.SingleAsync());
        SaleProductDraft[] invoice = [wax with { Stock = wax.Stock + 10 }, new() { Name = "Gogle Uvex", Price = 199m, Stock = 2 }];
        var products = Products();

        (await products.SaveByAssistantAsync(_shop, [.. invoice, new() { Name = "Bez ceny", Stock = 1 }], _owner, "Faktura", true))
            .Value.Should().BeOfType<SaleRefused>().Which.Message.Should().StartWith("„Bez ceny”");
        await using (var db = pg.CreateDbContext())
            (await db.SaleProducts.SingleAsync()).StockQuantity.Should().Be(5);

        var saved = (await products.SaveByAssistantAsync(_shop, invoice, _owner, "Faktura", true)).Value.Should().BeOfType<GoodsBatchSaved>().Subject;
        await using (var db = pg.CreateDbContext())
            (await db.SaleProducts.OrderBy(p => p.Name).Select(p => p.StockQuantity).ToListAsync()).Should().Equal(2, 15);

        (await Changes().UndoAsync(_shop, saved.Change.Id, _owner)).Value.Should().BeOfType<AiUndone>();
        await using (var db = pg.CreateDbContext())
            (await db.SaleProducts.SingleAsync(p => !p.IsDeleted)).StockQuantity.Should().Be(5);
    }

    [Fact]
    public async Task AnotherShopNeitherSeesNorUndoesTheChange()
    {
        await SeedAsync(AiWriteMode.AutoExecute);
        await Chat().HandleAsync("change_goods", """{"goods":"Swix PS7","price":49}""", Turn("1"));
        var change = (await Changes().ReadRecentAsync(_shop, 5)).Single();
        var other = Guid.NewGuid();

        (await Changes().ReadRecentAsync(other, 5)).Should().BeEmpty();
        (await Changes().UndoAsync(other, change.Id, _owner)).Value.Should().BeOfType<AiUndoRefused>();

        await using var db = pg.CreateDbContext();
        (await db.SaleProducts.SingleAsync()).Price.Should().Be(49m);
    }

    private ChatToolHandler Chat()
    {
        var factory = new Factory(pg);
        var writes = new WriteToolService(factory, Mock.Of<IRentalLifecycleService>(), Mock.Of<ISmsSender>(), Mock.Of<IAuditLogger>(), _cache,
            NullLogger<WriteToolService>.Instance);
        return new(null!, null!, writes, new GoodsTools(factory, Products(), Mock.Of<IAuditLogger>(), _cache), _cache, NullLogger<ChatToolHandler>.Instance);
    }

    private SaleProducts Products() => new(new Factory(pg),
        new ImageVariantService(Mock.Of<IFileStorage>(), NullLogger<ImageVariantService>.Instance), Mock.Of<IAuditLogger>(), NullLogger<SaleProducts>.Instance);

    private AiChanges Changes() => new(new Factory(pg), Mock.Of<IAuditLogger>());

    private ChatToolContext Turn(string request, Guid? person = null) => new() { TenantId = _shop, UserId = (person ?? _owner.UserId).ToString(), UserEmail = _owner.Name, RequestId = request };

    private static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement;

    private async Task SetAsync(Action<SaleProduct> change)
    {
        await using var db = pg.CreateDbContext();
        change(await db.SaleProducts.SingleAsync());
        await db.SaveChangesAsync();
    }

    private async Task SeedAsync(AiWriteMode mode = AiWriteMode.Suggest)
    {
        await pg.ResetDataAsync();
        await using var db = pg.CreateDbContext();
        db.Tenants.Add(new Tenant { Id = _shop, Name = "Narty i spółka", AiWriteMode = mode });
        db.Customers.Add(new Customer { Id = _customer, TenantId = _shop, FullName = "Klient Testowy", Email = "klient@example.test", Notes = "Stały klient" });
        db.SaleProducts.Add(new SaleProduct { Id = _wax, TenantId = _shop, Name = "Swix PS7", Producer = "Swix", Category = "Woski", Price = 45m, StockQuantity = 5, IsActive = true });
        await db.SaveChangesAsync();
    }

    private sealed class Factory(PostgresFixture pg) : IDbContextFactory<ApplicationDbContext>
    {
        public ApplicationDbContext CreateDbContext() => pg.CreateUnscopedDbContext();
        public Task<ApplicationDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) => Task.FromResult(CreateDbContext());
    }
}
