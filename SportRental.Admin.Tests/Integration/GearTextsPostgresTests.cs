using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using SportRental.Admin.Services.Ai;
using SportRental.Admin.Services.Logging;
using SportRental.Admin.Tests.Integration.Infrastructure;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;

namespace SportRental.Admin.Tests.Integration;

/// <summary>Zapis i cofanie opisów sprzętu od asystenta. Samo pisanie sprawdzamy na prawdziwym modelu, ręcznie przed wdrożeniem.</summary>
[Collection("postgres")]
[Trait("Category", "KombajnIntegration")]
public sealed class GearTextsPostgresTests(PostgresFixture pg)
{
    private readonly Guid _shop = Guid.NewGuid();
    private readonly Guid _other = Guid.NewGuid();
    private readonly Guid _skis = Guid.NewGuid();
    private readonly Guid _helmet = Guid.NewGuid();
    private readonly Guid _foreign = Guid.NewGuid();
    private readonly AiActor _owner = new(Guid.NewGuid(), "sklep@example.test");

    [Fact]
    public async Task SavedTextsSkipNewerOnesAndUndoBringsBackThePreviousState()
    {
        await SeedAsync();
        await SetAsync(_helmet, "Kask po przeglądzie, rozmiar M.");
        GearText[] proposals =
        [
            new(_skis, "Narty", null, "  Narty na przygotowane trasy.  "),
            new(_helmet, "Kask", null, "Opis, który przyszedł za późno."),
            new(_foreign, "Cudze", null, "Cudzy sprzęt.")
        ];

        (await Texts().SaveAsync(_shop, proposals, _owner)).Should().Be(1);
        (await Texts().SaveAsync(_shop, proposals, _owner)).Should().Be(0);

        AiChange change;
        await using (var db = pg.CreateDbContext())
        {
            (await TextAsync(db, _skis)).Should().Be("Narty na przygotowane trasy.");
            (await TextAsync(db, _helmet)).Should().Be("Kask po przeglądzie, rozmiar M.");
            (await TextAsync(db, _foreign)).Should().BeNull();
            change = await db.AiChanges.SingleAsync();
            change.Summary.Should().Be("Opisy sprzętu: Narty");
            change.Steps.Should().Equal(new GearTextStep(_skis, null, "Narty na przygotowane trasy."));
        }

        (await Changes().UndoAsync(_shop, change.Id, _owner)).Value.Should().BeOfType<AiUndone>();
        await using (var db = pg.CreateDbContext())
            (await TextAsync(db, _skis)).Should().BeNull();
    }

    [Fact]
    public async Task UndoKeepsATextImprovedByHand()
    {
        await SeedAsync();
        await Texts().SaveAsync(_shop, [new(_skis, "Narty", null, "Opis asystenta."), new(_helmet, "Kask", null, "Opis kasku.")], _owner);
        await SetAsync(_skis, "Narty 168 cm, rocznik 2025.");
        Guid change;
        await using (var db = pg.CreateDbContext())
            change = (await db.AiChanges.SingleAsync()).Id;

        (await Changes().UndoAsync(_shop, change, _owner)).Value.Should().BeOfType<AiUndoRefused>().Which.Message.Should().Contain("Narty");

        await using var check = pg.CreateDbContext();
        (await TextAsync(check, _skis)).Should().Be("Narty 168 cm, rocznik 2025.");
        (await TextAsync(check, _helmet)).Should().Be("Opis kasku.", "cofnięcie robi wszystko albo nic");
    }

    private GearTexts Texts() => new(null!, null!, new Factory(pg), Mock.Of<IAuditLogger>(), NullLogger<GearTexts>.Instance);

    private AiChanges Changes() => new(new Factory(pg), Mock.Of<IAuditLogger>());

    private static Task<string?> TextAsync(ApplicationDbContext db, Guid id) => db.Products.Where(p => p.Id == id).Select(p => p.Description).SingleAsync();

    private async Task SetAsync(Guid id, string text)
    {
        await using var db = pg.CreateDbContext();
        await db.Products.Where(p => p.Id == id).ExecuteUpdateAsync(s => s.SetProperty(p => p.Description, text));
    }

    private async Task SeedAsync()
    {
        await pg.ResetDataAsync();
        await using var db = pg.CreateDbContext();
        db.Tenants.AddRange(new Tenant { Id = _shop, Name = "Narty" }, new Tenant { Id = _other, Name = "Rowery" });
        db.Products.AddRange(Gear(_skis, _shop, "Narty"), Gear(_helmet, _shop, "Kask"), Gear(_foreign, _other, "Cudze"));
        await db.SaveChangesAsync();
    }

    private static Product Gear(Guid id, Guid shop, string name) => new()
    {
        Id = id, TenantId = shop, Name = name, Sku = name, DailyPrice = 50m, IsActive = true, Available = true, AvailableQuantity = 1
    };

    private sealed class Factory(PostgresFixture pg) : IDbContextFactory<ApplicationDbContext>
    {
        public ApplicationDbContext CreateDbContext() => pg.CreateDbContext();
    }
}
