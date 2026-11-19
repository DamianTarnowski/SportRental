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
/// Gdy `SR_TEST_DB` nie jest ustawiona, fallbackuje do Testcontainers.PostgreSql.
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
        else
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

    public ApplicationDbContext CreateDbContext()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseNpgsql(ConnectionString)
            .Options;
        return new ApplicationDbContext(options);
    }

    /// <summary>
    /// Czyści wszystkie tabele danych domenowych zachowując schemat.
    /// </summary>
    public async Task ResetDataAsync()
    {
        await using var ctx = CreateDbContext();
        var tables = new[]
        {
            "\"RentalItemReviews\"",
            "\"RentalReviews\"",
            "\"CustomerReviews\"",
            "\"RentalConfirmations\"",
            "\"RentalReminderDeliveries\"",
            "\"RentalItems\"",
            "\"Rentals\"",
            "\"GuestOrderAccessTokens\"",
            "\"MarketplaceOrders\"",
            "\"ReservationHolds\"",
            "\"CheckoutSessions\"",
            "\"SmsConfirmations\"",
            "\"AuditLogs\"",
            "\"ErrorLogs\"",
            "\"kombajn_error_occurrences\"",
            "ziarno_usage.llm_usage",
            "ziarno_usage.llm_budget_reservations",
            "ziarno_usage.llm_budget_settlements",
            "ziarno_usage.llm_budget_spent",
            "\"UserFeedbacks\"",
            "\"ChatMessages\"",
            "\"ChatConversations\"",
            "\"ChatSettings\"",
            "\"PriceRules\"",
            "\"Invoices\"",
            "\"InvoiceCounters\"",
            "\"KsefConfigs\"",
            "\"DiscountRedemptions\"",
            "\"DiscountCodes\"",
            "\"VoucherRedemptions\"",
            "\"Vouchers\"",
            "\"GoogleCalendarEvents\"",
            "\"GoogleCalendarConfigs\"",
            "\"BusinessHoursExceptions\"",
            "\"BusinessHoursDays\"",
            "\"BusinessHoursSchedules\"",
            "\"EmployeeInvitations\"",
            "\"EmployeePermissions\"",
            "\"Employees\"",
            "\"TenantInvitations\"",
            "\"TenantUsers\"",
            "\"RefreshTokens\"",
            "\"Customers\"",
            "\"Products\"",
            "\"ProductCategories\"",
            "\"ContractTemplates\"",
            "\"CompanyInfos\"",
            "\"Tenants\"",
            "\"AspNetUserRoles\"",
            "\"AspNetUserClaims\"",
            "\"AspNetUserLogins\"",
            "\"AspNetUserTokens\"",
            "\"AspNetUsers\"",
            "\"AspNetRoles\"",
            "\"AspNetRoleClaims\""
        };

        foreach (var t in tables)
        {
            try
            {
#pragma warning disable EF1002 // Stała lista nazw tabel testowych bez wejścia zewnętrznego
                await ctx.Database.ExecuteSqlRawAsync($"TRUNCATE {t} CASCADE");
#pragma warning restore EF1002
            }
            catch
            {
                // Tabela może nie istnieć jeśli model się różni — pomijamy.
            }
        }
    }
}

[CollectionDefinition("postgres")]
public sealed class PostgresCollection : ICollectionFixture<PostgresFixture> { }
