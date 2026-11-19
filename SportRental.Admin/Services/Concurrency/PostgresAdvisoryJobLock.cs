using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Npgsql;

namespace SportRental.Admin.Services.Concurrency;

/// <summary>
/// Rozproszona blokada wzajemnego wykluczania dla cyklicznych zadań w tle (<see cref="IHostedService"/>).
/// Zapobiega równoległemu dublowaniu powiadomień SMS/e-mail i czyszczeń podczas rolling deployu
/// lub skalowania poziomego na wielu instancjach.
/// </summary>
public interface IPostgresJobLock
{
    /// <summary>
    /// Próbuje nieblokująco przejąć blokadę dla zadania <paramref name="jobName"/>.
    /// Zwraca uchwyt <see cref="IAsyncDisposable"/> do zwolnienia po zakończeniu przebiegu,
    /// albo <see langword="null"/>, gdy blokadę trzyma już inna instancja.
    /// </summary>
    Task<IAsyncDisposable?> TryAcquireAsync(string jobName, CancellationToken ct = default);
}

/// <summary>
/// Implementacja <see cref="IPostgresJobLock"/> oparta o sesyjne blokady doradcze PostgreSQL
/// (<c>pg_try_advisory_lock</c> / <c>pg_advisory_unlock</c>). W środowiskach bez realnego
/// <see cref="NpgsqlDataSource"/> (np. testy jednostkowe InMemory) zwraca bezpieczną pustą dzierżawę.
/// </summary>
public sealed class PostgresAdvisoryJobLock : IPostgresJobLock
{
    private readonly NpgsqlDataSource? _dataSource;
    private readonly ILogger<PostgresAdvisoryJobLock> _logger;

    public PostgresAdvisoryJobLock(
        NpgsqlDataSource? dataSource,
        ILogger<PostgresAdvisoryJobLock> logger)
    {
        _dataSource = dataSource;
        _logger = logger;
    }

    public async Task<IAsyncDisposable?> TryAcquireAsync(string jobName, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(jobName);

        if (_dataSource is null)
        {
            return NoOpLease.Instance;
        }

        var lockKey = ComputeLockKey(jobName);
        var connection = await _dataSource.OpenConnectionAsync(ct);

        try
        {
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = "SELECT pg_try_advisory_lock(@key)";
            cmd.Parameters.AddWithValue("key", lockKey);

            var result = await cmd.ExecuteScalarAsync(ct);
            var acquired = result is bool b && b;

            if (!acquired)
            {
                await connection.DisposeAsync();
                _logger.LogDebug(
                    "Zadanie w tle {JobName} pominięte — blokada doradcza PostgreSQL ({LockKey}) jest zajęta przez inną instancję.",
                    jobName,
                    lockKey);
                return null;
            }

            return new AdvisoryLockLease(connection, lockKey, jobName, _logger);
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    /// <summary>
    /// Deterministyczny 64-bitowy klucz blokady PostgreSQL wyliczany ze skrótu SHA-256 nazwy zadania.
    /// </summary>
    public static long ComputeLockKey(string jobName)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"sportrental:advisory-lock:v1:{jobName.Trim()}"));
        return BinaryPrimitives.ReadInt64BigEndian(hash.AsSpan(0, 8));
    }

    private sealed class AdvisoryLockLease(
        NpgsqlConnection connection,
        long lockKey,
        string jobName,
        ILogger logger) : IAsyncDisposable
    {
        private int _disposed;

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            try
            {
                await using var cmd = connection.CreateCommand();
                cmd.CommandTimeout = 5;
                cmd.CommandText = "SELECT pg_advisory_unlock(@key)";
                cmd.Parameters.AddWithValue("key", lockKey);
                await cmd.ExecuteScalarAsync(CancellationToken.None);
            }
            catch (Exception ex)
            {
                // Zerwane połączenie automatycznie zwalnia sesyjną blokadę doradczą po stronie PostgreSQL.
                logger.LogDebug(ex, "Nie udało się jawnie zwolnić blokady doradczej {JobName} ({LockKey}); połączenie zostanie zamknięte.", jobName, lockKey);
            }
            finally
            {
                await connection.DisposeAsync();
            }
        }
    }

    private sealed class NoOpLease : IAsyncDisposable
    {
        public static readonly NoOpLease Instance = new();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
