using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using SportRental.Infrastructure.Data;
using Testcontainers.PostgreSql;
using Xunit;
using Ziarno.Usage.PostgreSql;

namespace SportRental.Admin.Tests.Integration.Infrastructure;

/// <summary>
/// Udostępnia izolowaną bazę PostgreSQL dla testów integracyjnych.
/// Gdy zmienna `SR_TEST_DB` jest ustawiona, tworzy tymczasową bazę
/// bezpośrednio na lokalnym klastrze PostgreSQL (bez Dockera) i usuwa ją po zakończeniu kolekcji.
/// Kontener testowy wymaga jawnego SR_TEST_USE_CONTAINERS=1. Bez konfiguracji
/// nie uruchamiamy usług ani nie szukamy domyślnej bazy aplikacji.
/// </summary>
public sealed class PostgresFixture : IAsyncLifetime
{
    private PostgreSqlContainer? _container;
    private string? _adminConnectionString;
    private string? _ephemeralDatabaseName;

    public string ConnectionString { get; private set; } = string.Empty;

    public async Task InitializeAsync()
    {
        var kombajnConn = Environment.GetEnvironmentVariable("KOMBAJN_DB_CONNECTION_STRING");
        var envConn = Environment.GetEnvironmentVariable("SR_TEST_DB");
        if (!string.IsNullOrWhiteSpace(kombajnConn))
        {
            // Kombajn gate dostarcza już odizolowany klon z wygranym schematem (--kombajn-migrate) i rolą bez CREATEDB.
            ConnectionString = new NpgsqlConnectionStringBuilder(kombajnConn).ConnectionString;
            await using var kombajnCtx = CreateDbContext();
            await kombajnCtx.Database.MigrateAsync();
            await EnsureZiarnoSchemasAsync();
            return;
        }

        if (!string.IsNullOrWhiteSpace(envConn))
        {
            var adminBuilder = new NpgsqlConnectionStringBuilder(envConn);
            _adminConnectionString = adminBuilder.ConnectionString;
            _ephemeralDatabaseName = $"sr_pg_fx_{Guid.NewGuid():N}";

            await using (var adminConn = new NpgsqlConnection(_adminConnectionString))
            {
                await adminConn.OpenAsync();
                await using var createCmd = adminConn.CreateCommand();
                createCmd.CommandText = $"CREATE DATABASE \"{_ephemeralDatabaseName}\";";
                await createCmd.ExecuteNonQueryAsync();
            }

            var testDbBuilder = new NpgsqlConnectionStringBuilder(envConn)
            {
                Database = _ephemeralDatabaseName
            };
            ConnectionString = testDbBuilder.ConnectionString;
        }
        else if (Environment.GetEnvironmentVariable("SR_TEST_USE_CONTAINERS") == "1")
        {
            _container = new PostgreSqlBuilder("postgres:17-alpine")
                .WithLogger(NullLogger.Instance)
                .WithDatabase("sr_tests")
                .WithUsername("sr_test")
                .WithPassword("sr_test_pass")
                .WithCleanUp(true)
                .Build();

            await _container.StartAsync();
            ConnectionString = _container.GetConnectionString();
        }
        else
        {
            throw new InvalidOperationException(
                "Testy PostgreSQL wymagają izolowanej bazy. Ustaw SR_TEST_DB dla klastra testowego z prawem " +
                "tworzenia baz albo uruchom bramkę Kombajnu. Instrukcja w doc/TESTING_GUIDE.md.");
        }

        await using var ctx = CreateDbContext();
        await ctx.Database.EnsureCreatedAsync();
        await EnsureZiarnoSchemasAsync();
    }

    private async Task EnsureZiarnoSchemasAsync()
    {
        await using var usage = new PostgresUsageSink(new PostgresUsageOptions { ConnectionString = ConnectionString });
        await usage.EnsureCreatedAsync();
        await using var budget = new PostgresLlmBudget(new PostgresBudgetOptions { ConnectionString = ConnectionString });
        await budget.EnsureCreatedAsync();
    }

    public async Task DisposeAsync()
    {
        if (!string.IsNullOrWhiteSpace(_ephemeralDatabaseName) && !string.IsNullOrWhiteSpace(_adminConnectionString))
        {
            await using (var targetConn = new NpgsqlConnection(ConnectionString))
            {
                NpgsqlConnection.ClearPool(targetConn);
            }

            await using var adminConn = new NpgsqlConnection(_adminConnectionString);
            await adminConn.OpenAsync();
            await using var dropCmd = adminConn.CreateCommand();
            dropCmd.CommandText = $"DROP DATABASE IF EXISTS \"{_ephemeralDatabaseName}\" WITH (FORCE);";
            await dropCmd.ExecuteNonQueryAsync();
            return;
        }

        if (_container is not null)
        {
            await _container.DisposeAsync();
        }
    }

    /// <summary>Context for arranging and asserting data across all tenants.</summary>
    public ApplicationDbContext CreateDbContext() => CreateUnscopedDbContext().EnableSystemCrossTenantAccess();

    /// <summary>What the application factory returns: tenant data stays blocked until the code under test picks a scope.</summary>
    public ApplicationDbContext CreateUnscopedDbContext()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseNpgsql(ConnectionString)
            .Options;
        return new ApplicationDbContext(options);
    }

    // All targets are part of the migrated model or EnsureZiarnoSchemasAsync.
    // PostgreSQL clears them atomically, acquiring each table lock once. Never
    // hide a partial cleanup: the next test cannot assume isolation after a failure.
    private const string ResetSql = """
        TRUNCATE TABLE
            public."RentalItemReviews", public."RentalReviews", public."CustomerReviews",
            public."RentalConfirmations", public."RentalReminderDeliveries", public."RentalItems",
            public."Rentals", public."GuestOrderAccessTokens", public."MarketplaceOrders",
            public."ReservationHolds", public."CheckoutSessions", public."SmsConfirmations",
            public."AuditLogs", public."ErrorLogs", public."kombajn_error_occurrences",
            ziarno_usage.llm_usage, ziarno_usage.llm_budget_reservations, ziarno_usage.llm_budget_settlements,
            ziarno_usage.llm_budget_spent, public."UserFeedbacks", public."ChatMessages",
            public."ChatConversations", public."ChatSettings", public."PriceRules",
            public."AiChanges", public."SaleOrderLines", public."SaleOrders", public."SaleProducts",
            public."Invoices", public."InvoiceCounters", public."KsefConfigs",
            public."DiscountRedemptions", public."DiscountCodes", public."VoucherRedemptions",
            public."Vouchers", public."GoogleCalendarEvents", public."GoogleCalendarConfigs",
            public."BusinessHoursExceptions", public."BusinessHoursDays", public."BusinessHoursSchedules",
            public."EmployeeInvitations", public."EmployeePermissions", public."Employees",
            public."TenantInvitations", public."TenantUsers", public."RefreshTokens",
            public."Customers", public."Products", public."ProductCategories",
            public."ContractTemplates", public."CompanyInfos", public."Tenants",
            public."AspNetUserRoles", public."AspNetUserClaims", public."AspNetUserLogins",
            public."AspNetUserTokens", public."AspNetUsers", public."AspNetRoles",
            public."AspNetRoleClaims"
        CASCADE
        """;

    public async Task ResetDataAsync()
    {
        await using var db = CreateDbContext();
        await db.Database.ExecuteSqlRawAsync(ResetSql);
    }
}

[CollectionDefinition("postgres")]
public sealed class PostgresCollection : ICollectionFixture<PostgresFixture> { }
