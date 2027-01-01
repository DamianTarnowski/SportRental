using System.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace SportRental.Infrastructure.Data;

/// <summary>
/// Executes database work inside a PostgreSQL <see cref="IsolationLevel.Serializable"/> transaction,
/// automatically retrying transient <c>40001</c> (<c>serialization_failure</c>) and <c>40P01</c>
/// (<c>deadlock_detected</c>) conflicts on a fresh <see cref="ApplicationDbContext"/>.
/// Falls back cleanly on providers that do not support relational transactions (e.g., EF Core InMemory).
/// </summary>
public static class PostgresSerializationRetry
{
    private const string SerializationFailureSqlState = "40001";
    private const string DeadlockDetectedSqlState = "40P01";

    public static Task<TResult> ExecuteAsync<TResult>(
        IDbContextFactory<ApplicationDbContext> dbFactory,
        Func<ApplicationDbContext, bool, CancellationToken, Task<TResult>> operation,
        Guid? tenantId = null,
        int maxAttempts = 5,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(operation);
        return ExecuteConditionalAsync(
            dbFactory,
            async (db, isPostgres, ct) => (await operation(db, isPostgres, ct), true),
            tenantId,
            maxAttempts,
            cancellationToken);
    }

    public static async Task<TResult> ExecuteConditionalAsync<TResult>(
        IDbContextFactory<ApplicationDbContext> dbFactory,
        Func<ApplicationDbContext, bool, CancellationToken, Task<(TResult Result, bool Commit)>> operation,
        Guid? tenantId = null,
        int maxAttempts = 5,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dbFactory);
        ArgumentNullException.ThrowIfNull(operation);
        if (maxAttempts < 1)
            throw new ArgumentOutOfRangeException(nameof(maxAttempts));

        for (var attempt = 1; ; attempt++)
        {
            await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
            if (tenantId.HasValue)
            {
                db.RequireTenant(tenantId.Value);
            }

            var isPostgres = db.Database.ProviderName?.Contains("Npgsql", StringComparison.OrdinalIgnoreCase) == true;
            var isRelational = db.Database.IsRelational();

            IDbContextTransaction? tx = null;
            try
            {
                if (isRelational)
                {
                    tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
                }

                var (result, shouldCommit) = await operation(db, isPostgres, cancellationToken);

                if (tx is not null)
                {
                    if (shouldCommit)
                    {
                        await tx.CommitAsync(cancellationToken);
                    }
                    else
                    {
                        await tx.RollbackAsync(CancellationToken.None);
                    }
                }

                return result;
            }
            catch (Exception ex) when (attempt < maxAttempts && IsTransientSerializationConflict(ex))
            {
                if (tx is not null)
                {
                    try { await tx.RollbackAsync(CancellationToken.None); } catch { /* connection may already be aborted */ }
                }

                // Losowy odstęp z całego, rosnącego przedziału. Przy prawie równych odstępach te same zapisy zderzałyby się za każdym razem.
                await Task.Delay(Random.Shared.Next(10, Math.Min(1_000, 40 << Math.Min(attempt, 5))), cancellationToken);
            }
            finally
            {
                if (tx is not null)
                {
                    await tx.DisposeAsync();
                }
            }
        }
    }

    public static bool IsTransientSerializationConflict(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is PostgresException pgEx &&
                (string.Equals(pgEx.SqlState, SerializationFailureSqlState, StringComparison.Ordinal) ||
                 string.Equals(pgEx.SqlState, DeadlockDetectedSqlState, StringComparison.Ordinal)))
            {
                return true;
            }
        }

        return false;
    }
}
