using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Persistence.PostgreSql.Shared;
using Npgsql;

namespace Lari.AI.Persistence.PostgreSql.Identity;

/// <summary>
/// Durable login-attempt counters (table <c>lari_login_attempts</c>), so a lockout survives an API restart and is shared by
/// replicas. An entry expires once it has been idle for <see cref="DefaultEntryLifetime"/> and any lockout has ended; a read
/// ignores a row past its expiry, and one write in every 64 also deletes a batch of expired rows so the table cannot grow
/// without bound.
/// </summary>
public sealed class PostgresLoginAttemptStore : PostgresStoreBase, ILoginAttemptStore
{
    /// <summary>Idle time after which an entry (without a lockout) is dropped; the MongoDB and in-memory stores use the same value.</summary>
    public static readonly TimeSpan DefaultEntryLifetime = TimeSpan.FromMinutes(15);

    private const int PurgeEvery = 64;
    private const int PurgeBatch = 500;

    private const string CreateTableSql = """
        CREATE TABLE IF NOT EXISTS lari_login_attempts (
            attempt_key TEXT PRIMARY KEY,
            failure_count INT NOT NULL,
            locked_until TIMESTAMPTZ NULL,
            expires_at TIMESTAMPTZ NOT NULL
        );
        CREATE INDEX IF NOT EXISTS ix_lari_login_attempts_expiry ON lari_login_attempts (expires_at);
        """;

    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _entryLifetime;
    private int _writes;

    /// <summary>Creates the store over the given data source with the system clock and <see cref="DefaultEntryLifetime"/>; the <c>lari_login_attempts</c> table is created on first use.</summary>
    /// <param name="dataSource">The Npgsql data source the store opens its connections from.</param>
    public PostgresLoginAttemptStore(NpgsqlDataSource dataSource)
        : this(dataSource, null, null)
    {
    }

    /// <summary>Creates the store over the given data source with an explicit clock and entry lifetime.</summary>
    /// <param name="dataSource">The Npgsql data source the store opens its connections from.</param>
    /// <param name="timeProvider">Time source for expiry decisions; <see cref="TimeProvider.System"/> when <c>null</c>.</param>
    /// <param name="entryLifetime">Idle time after which an entry without a lockout expires; <see cref="DefaultEntryLifetime"/> when <c>null</c>.</param>
    public PostgresLoginAttemptStore(NpgsqlDataSource dataSource, TimeProvider? timeProvider, TimeSpan? entryLifetime)
        : base(dataSource, CreateTableSql)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
        _entryLifetime = entryLifetime ?? DefaultEntryLifetime;
    }

    /// <inheritdoc />
    /// <remarks>Returns <c>null</c> for a missing entry and for one past its expiry.</remarks>
    /// <exception cref="ArgumentException"><paramref name="key"/> is null or empty.</exception>
    public async ValueTask<LoginAttemptState?> GetAsync(string key, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT failure_count, locked_until FROM lari_login_attempts WHERE attempt_key = @key AND expires_at > @now",
            connection);
        command.Parameters.AddWithValue("key", key);
        command.Parameters.Add(PostgresSql.Timestamp("now", _timeProvider.GetUtcNow()));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new LoginAttemptState(reader.GetInt32(0), PostgresSql.ReadNullableTimestamp(reader, 1))
            : null;
    }

    /// <inheritdoc />
    /// <remarks>
    /// Upserts the counter; the entry expires after the idle lifetime, or when the lockout ends if that is later. Every 64th write in this
    /// instance also deletes up to 500 expired rows.
    /// </remarks>
    /// <exception cref="ArgumentException"><paramref name="key"/> is null or empty.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="state"/> is <c>null</c>.</exception>
    public async ValueTask SetAsync(string key, LoginAttemptState state, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        ArgumentNullException.ThrowIfNull(state);
        var now = _timeProvider.GetUtcNow();
        var expiresAt = now.Add(_entryLifetime);
        if (state.LockedUntil is { } lockedUntil && lockedUntil > expiresAt)
        {
            expiresAt = lockedUntil;
        }

        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using (var command = new NpgsqlCommand(
            """
            INSERT INTO lari_login_attempts (attempt_key, failure_count, locked_until, expires_at)
            VALUES (@key, @count, @locked, @expires)
            ON CONFLICT (attempt_key) DO UPDATE
            SET failure_count = EXCLUDED.failure_count, locked_until = EXCLUDED.locked_until, expires_at = EXCLUDED.expires_at
            """,
            connection))
        {
            command.Parameters.AddWithValue("key", key);
            command.Parameters.AddWithValue("count", state.FailureCount);
            command.Parameters.Add(PostgresSql.Timestamp("locked", state.LockedUntil));
            command.Parameters.Add(PostgresSql.Timestamp("expires", expiresAt));
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        if (Interlocked.Increment(ref _writes) % PurgeEvery == 0)
        {
            await using var purge = new NpgsqlCommand(
                $"DELETE FROM lari_login_attempts WHERE attempt_key IN (SELECT attempt_key FROM lari_login_attempts WHERE expires_at <= @now LIMIT {PurgeBatch})",
                connection);
            purge.Parameters.Add(PostgresSql.Timestamp("now", now));
            await purge.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    /// <inheritdoc />
    /// <remarks>One upsert with <c>RETURNING</c>; the row lock serializes concurrent failures. A locked row is left unchanged.</remarks>
    /// <exception cref="ArgumentException"><paramref name="key"/> is null or empty.</exception>
    public async ValueTask<LoginAttemptIncrement> IncrementAsync(
        string key,
        int maxAttempts,
        TimeSpan lockoutDuration,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        var now = _timeProvider.GetUtcNow();
        var lockUntil = now.Add(lockoutDuration);
        var idleExpiry = now.Add(_entryLifetime);
        var lockedExpiry = lockUntil > idleExpiry ? lockUntil : idleExpiry;

        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using (var command = new NpgsqlCommand(
            """
            INSERT INTO lari_login_attempts AS a (attempt_key, failure_count, locked_until, expires_at)
            VALUES (@key, 1,
                CASE WHEN 1 >= @max THEN @lock ELSE NULL END,
                CASE WHEN 1 >= @max THEN @lockedExpiry ELSE @idleExpiry END)
            ON CONFLICT (attempt_key) DO UPDATE
            SET failure_count = CASE WHEN a.expires_at <= @now THEN 1 ELSE a.failure_count + 1 END,
                locked_until = CASE WHEN (CASE WHEN a.expires_at <= @now THEN 1 ELSE a.failure_count + 1 END) >= @max THEN @lock ELSE NULL END,
                expires_at = CASE WHEN (CASE WHEN a.expires_at <= @now THEN 1 ELSE a.failure_count + 1 END) >= @max THEN @lockedExpiry ELSE @idleExpiry END
            WHERE a.locked_until IS NULL OR a.locked_until <= @now
            RETURNING failure_count, locked_until
            """,
            connection))
        {
            command.Parameters.AddWithValue("key", key);
            command.Parameters.AddWithValue("max", maxAttempts);
            command.Parameters.Add(PostgresSql.Timestamp("now", now));
            command.Parameters.Add(PostgresSql.Timestamp("lock", lockUntil));
            command.Parameters.Add(PostgresSql.Timestamp("lockedExpiry", lockedExpiry));
            command.Parameters.Add(PostgresSql.Timestamp("idleExpiry", idleExpiry));
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                return new LoginAttemptIncrement(
                    new LoginAttemptState(reader.GetInt32(0), PostgresSql.ReadNullableTimestamp(reader, 1)),
                    AlreadyLocked: false);
            }
        }

        // No row came back: the key is locked.
        var current = await GetAsync(key, cancellationToken);
        return new LoginAttemptIncrement(current ?? new LoginAttemptState(maxAttempts, lockUntil), AlreadyLocked: true);
    }

    /// <inheritdoc />
    /// <exception cref="ArgumentException"><paramref name="key"/> is null or empty.</exception>
    public async ValueTask ResetAsync(string key, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand("DELETE FROM lari_login_attempts WHERE attempt_key = @key", connection);
        command.Parameters.AddWithValue("key", key);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
