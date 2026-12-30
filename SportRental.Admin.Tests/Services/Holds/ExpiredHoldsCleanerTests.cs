using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SportRental.Admin.Services.Holds;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;

namespace SportRental.Admin.Tests.Services.Holds;

public class ExpiredHoldsCleanerTests : IDisposable
{
    private readonly ServiceProvider _serviceProvider;
    private readonly ApplicationDbContext _db;
    private readonly ExpiredHoldsCleaner _cleaner;
    private readonly Guid _tenantId = Guid.NewGuid();

    public ExpiredHoldsCleanerTests()
    {
        var dbName = Guid.NewGuid().ToString();
        var services = new ServiceCollection();
        services.AddDbContextFactory<ApplicationDbContext>(opts => opts.UseInMemoryDatabase(dbName));
        _serviceProvider = services.BuildServiceProvider();

        _db = _serviceProvider.GetRequiredService<IDbContextFactory<ApplicationDbContext>>().CreateDbContext();
        _db.SetTenant(_tenantId);
        _cleaner = new ExpiredHoldsCleaner(
            _serviceProvider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<ExpiredHoldsCleaner>.Instance);
    }

    [Fact]
    public async Task CleanExpiredHolds_RemovesOnlyExpiredHolds()
    {
        // Arrange
        var now = DateTime.UtcNow;
        var productId = Guid.NewGuid();

        var expiredHold1 = new ReservationHold
        {
            Id = Guid.NewGuid(),
            TenantId = _tenantId,
            ProductId = productId,
            Quantity = 1,
            StartDateUtc = now.AddDays(-1),
            EndDateUtc = now.AddDays(1),
            ExpiresAtUtc = now.AddMinutes(-30),
            CreatedAtUtc = now.AddHours(-1)
        };

        var expiredHold2 = new ReservationHold
        {
            Id = Guid.NewGuid(),
            TenantId = _tenantId,
            ProductId = productId,
            Quantity = 2,
            StartDateUtc = now.AddDays(-1),
            EndDateUtc = now.AddDays(1),
            ExpiresAtUtc = now.AddMinutes(-10),
            CreatedAtUtc = now.AddHours(-1)
        };

        var activeHold = new ReservationHold
        {
            Id = Guid.NewGuid(),
            TenantId = _tenantId,
            ProductId = productId,
            Quantity = 1,
            StartDateUtc = now.AddDays(-1),
            EndDateUtc = now.AddDays(1),
            ExpiresAtUtc = now.AddMinutes(30),
            CreatedAtUtc = now.AddHours(-1)
        };

        await _db.ReservationHolds.AddRangeAsync(expiredHold1, expiredHold2, activeHold);
        await _db.SaveChangesAsync();

        // Act
        var deleted = await _cleaner.CleanExpiredHoldsOnceAsync(CancellationToken.None);

        // Assert
        deleted.Should().Be(2);
        var remaining = await _db.ReservationHolds.AsNoTracking().ToListAsync();
        remaining.Should().HaveCount(1);
        remaining[0].Id.Should().Be(activeHold.Id);
    }

    [Fact]
    public async Task CleanExpiredHolds_WhenNoExpiredHolds_DoesNothing()
    {
        // Arrange
        var now = DateTime.UtcNow;
        var productId = Guid.NewGuid();

        var activeHold1 = new ReservationHold
        {
            Id = Guid.NewGuid(),
            TenantId = _tenantId,
            ProductId = productId,
            Quantity = 1,
            StartDateUtc = now,
            EndDateUtc = now.AddDays(1),
            ExpiresAtUtc = now.AddMinutes(30),
            CreatedAtUtc = now
        };

        var activeHold2 = new ReservationHold
        {
            Id = Guid.NewGuid(),
            TenantId = _tenantId,
            ProductId = productId,
            Quantity = 2,
            StartDateUtc = now,
            EndDateUtc = now.AddDays(2),
            ExpiresAtUtc = now.AddHours(1),
            CreatedAtUtc = now
        };

        await _db.ReservationHolds.AddRangeAsync(activeHold1, activeHold2);
        await _db.SaveChangesAsync();

        // Act
        var deleted = await _cleaner.CleanExpiredHoldsOnceAsync(CancellationToken.None);

        // Assert
        deleted.Should().Be(0);
        var remaining = await _db.ReservationHolds.AsNoTracking().ToListAsync();
        remaining.Should().HaveCount(2);
    }

    [Fact]
    public async Task CleanExpiredHolds_WhenAllExpired_RemovesAll()
    {
        // Arrange
        var now = DateTime.UtcNow;
        var productId = Guid.NewGuid();

        for (int i = 0; i < 5; i++)
        {
            await _db.ReservationHolds.AddAsync(new ReservationHold
            {
                Id = Guid.NewGuid(),
                TenantId = _tenantId,
                ProductId = productId,
                Quantity = 1,
                StartDateUtc = now.AddDays(-2),
                EndDateUtc = now.AddDays(-1),
                ExpiresAtUtc = now.AddHours(-i - 1),
                CreatedAtUtc = now.AddHours(-2)
            });
        }
        await _db.SaveChangesAsync();

        // Act
        var deleted = await _cleaner.CleanExpiredHoldsOnceAsync(CancellationToken.None);

        // Assert
        deleted.Should().Be(5);
        var remaining = await _db.ReservationHolds.AsNoTracking().ToListAsync();
        remaining.Should().BeEmpty();
    }

    [Fact]
    public async Task ReservationHold_ShouldHaveRequiredProperties()
    {
        // Arrange
        var hold = new ReservationHold
        {
            Id = Guid.NewGuid(),
            TenantId = _tenantId,
            ProductId = Guid.NewGuid(),
            Quantity = 3,
            StartDateUtc = DateTime.UtcNow,
            EndDateUtc = DateTime.UtcNow.AddDays(5),
            ExpiresAtUtc = DateTime.UtcNow.AddMinutes(15),
            CustomerId = Guid.NewGuid(),
            SessionId = "session-123"
        };

        // Act
        await _db.ReservationHolds.AddAsync(hold);
        await _db.SaveChangesAsync();

        var saved = await _db.ReservationHolds.FindAsync(hold.Id);

        // Assert
        saved.Should().NotBeNull();
        saved!.TenantId.Should().Be(_tenantId);
        saved.Quantity.Should().Be(3);
        saved.CustomerId.Should().NotBeNull();
        saved.SessionId.Should().Be("session-123");
    }

    [Fact]
    public async Task CleanExpiredHolds_HandlesEdgeCaseExactlyExpired()
    {
        // Arrange
        var now = DateTime.UtcNow;
        var productId = Guid.NewGuid();

        var exactlyExpiredHold = new ReservationHold
        {
            Id = Guid.NewGuid(),
            TenantId = _tenantId,
            ProductId = productId,
            Quantity = 1,
            StartDateUtc = now,
            EndDateUtc = now.AddDays(1),
            ExpiresAtUtc = now,
            CreatedAtUtc = now.AddMinutes(-15)
        };

        await _db.ReservationHolds.AddAsync(exactlyExpiredHold);
        await _db.SaveChangesAsync();

        // Act
        var deleted = await _cleaner.CleanExpiredHoldsOnceAsync(CancellationToken.None);

        // Assert
        deleted.Should().Be(1);
    }

    public void Dispose()
    {
        _db.Dispose();
        _serviceProvider.Dispose();
    }
}
