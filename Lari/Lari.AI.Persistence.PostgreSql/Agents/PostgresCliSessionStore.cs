using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Persistence.PostgreSql.Shared;
using Npgsql;

namespace Lari.AI.Persistence.PostgreSql.Agents;

/// <summary>
/// Durable <see cref="ICliSessionStore"/>. The lease is taken with one conditional update, and a stale record is replaced
/// only when it is still unlocked, so two workers cannot both resume the same external session.
/// </summary>
public sealed class PostgresCliSessionStore : PostgresStoreBase, ICliSessionStore
{
    private const string CreateTableSql = """
        CREATE TABLE IF NOT EXISTS lari_cli_sessions (
            id UUID PRIMARY KEY,
            tenant_id TEXT NOT NULL,
            session_key TEXT NOT NULL,
            profile_id TEXT NOT NULL,
            profile_revision TEXT NOT NULL,
            connection_id TEXT NOT NULL,
            connection_revision TEXT NOT NULL,
            model TEXT NOT NULL,
            external_id TEXT NULL,
            cursor INT NOT NULL,
            expires_at TIMESTAMPTZ NOT NULL,
            locked_until TIMESTAMPTZ NULL,
            UNIQUE (tenant_id, session_key)
        );
        CREATE INDEX IF NOT EXISTS ix_lari_cli_sessions_expires ON lari_cli_sessions (expires_at);
        """;

    private const string Columns = "id, tenant_id, session_key, profile_id, profile_revision, connection_id, connection_revision, model, external_id, cursor, expires_at, locked_until";

    private readonly TimeProvider _clock;

    /// <summary>Creates the store over the given data source; the <c>lari_cli_sessions</c> table is created on first use.</summary>
    /// <param name="dataSource">The Npgsql data source the store opens its connections from.</param>
    /// <param name="clock">Time source for lease and expiry decisions; <see cref="TimeProvider.System"/> when <c>null</c>.</param>
    public PostgresCliSessionStore(NpgsqlDataSource dataSource, TimeProvider? clock = null)
        : base(dataSource, CreateTableSql) => _clock = clock ?? TimeProvider.System;

    /// <inheritdoc />
    /// <remarks>
    /// Up to five attempts. Each one first tries to resume an unlocked, unexpired record of the same profile, connection, model and revisions
    /// whose cursor equals <paramref name="cursor"/>. If the record is locked, a lease without persistence is returned. Otherwise a stale record
    /// is deleted (only while still unlocked) and a new record with a fresh id is inserted holding the lease; losing the insert race
    /// triggers another attempt. When contention persists, a non-persisting lease is returned.
    /// </remarks>
    public async ValueTask<CliSessionLease> AcquireAsync(
        string tenantId, string sessionKey, string profileId, string profileRevision, string connectionId, string connectionRevision,
        string model, int cursor, TimeSpan timeToLive, TimeSpan leaseFor, CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);

        for (var attempt = 0; attempt < 5; attempt++)
        {
            var now = _clock.GetUtcNow();

            // 1. Resume: only an unlocked, unexpired record of the same route whose cursor matches the transcript.
            var resumed = await QueryOne(connection,
                $"""
                UPDATE lari_cli_sessions SET locked_until = @lease
                WHERE tenant_id = @tenant AND session_key = @key AND profile_id = @profile AND profile_revision = @profileRevision
                  AND connection_id = @connection AND connection_revision = @connectionRevision AND model = @model
                  AND expires_at > @now AND external_id IS NOT NULL AND cursor = @cursor
                  AND (locked_until IS NULL OR locked_until <= @now)
                RETURNING {Columns}
                """,
                cancellationToken, ("lease", now + leaseFor), ("tenant", tenantId), ("key", sessionKey), ("profile", profileId),
                ("profileRevision", profileRevision), ("connection", connectionId), ("connectionRevision", connectionRevision),
                ("model", model), ("now", now), ("cursor", cursor));
            if (resumed is not null) return new CliSessionLease(resumed, true, true, []);

            var existing = await QueryOne(connection, $"SELECT {Columns} FROM lari_cli_sessions WHERE tenant_id = @tenant AND session_key = @key",
                cancellationToken, ("tenant", tenantId), ("key", sessionKey));

            // 2. A held lease means a concurrent attempt: this one runs from the transcript and persists nothing.
            if (existing is { LockedUntil: { } until } && until > now) return new CliSessionLease(existing, false, false, []);

            // 3. Replace the stale record (or create the first one) with a fresh record this attempt owns. The new record has
            // a new id (its private directory is keyed by it), so the stale one goes first, and only if still unlocked.
            if (existing is not null)
            {
                var deleted = await Execute(connection,
                    "DELETE FROM lari_cli_sessions WHERE id = @id AND (locked_until IS NULL OR locked_until <= @now)",
                    cancellationToken, ("id", existing.Id), ("now", now));
                if (deleted == 0) continue;
            }
            var created = new CliSessionRecord(Guid.NewGuid(), tenantId, sessionKey, profileId, profileRevision, connectionId,
                connectionRevision, model, null, cursor, now + timeToLive, now + leaseFor);
            var inserted = await Execute(connection,
                """
                INSERT INTO lari_cli_sessions (id, tenant_id, session_key, profile_id, profile_revision, connection_id, connection_revision, model, external_id, cursor, expires_at, locked_until)
                VALUES (@id, @tenant, @key, @profile, @profileRevision, @connection, @connectionRevision, @model, NULL, @cursor, @expires, @lease)
                ON CONFLICT (tenant_id, session_key) DO NOTHING
                """,
                cancellationToken, ("id", created.Id), ("tenant", tenantId), ("key", sessionKey), ("profile", profileId),
                ("profileRevision", profileRevision), ("connection", connectionId), ("connectionRevision", connectionRevision),
                ("model", model), ("cursor", cursor), ("expires", created.ExpiresAt), ("lease", created.LockedUntil!.Value));
            if (inserted == 1) return new CliSessionLease(created, false, true, existing is null ? [] : [existing.Id]);
            // A concurrent attempt inserted first: look again (it now holds the lease, so this one runs unpersisted).
        }

        // Persistently contended: run without persistence, which is always safe.
        var last = await QueryOne(connection, $"SELECT {Columns} FROM lari_cli_sessions WHERE tenant_id = @tenant AND session_key = @key",
            cancellationToken, ("tenant", tenantId), ("key", sessionKey));
        var nowFallback = _clock.GetUtcNow();
        return new CliSessionLease(last ?? new CliSessionRecord(Guid.NewGuid(), tenantId, sessionKey, profileId, profileRevision,
            connectionId, connectionRevision, model, null, cursor, nowFallback + timeToLive, nowFallback + leaseFor), false, false, []);
    }

    /// <inheritdoc />
    /// <remarks>Stores the external session id and cursor, extends the expiry by <paramref name="timeToLive"/> and releases the lease; it does not check who holds the lease.</remarks>
    public async ValueTask CommitAsync(Guid id, string externalId, int cursor, TimeSpan timeToLive, CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await Execute(connection,
            "UPDATE lari_cli_sessions SET external_id = @external, cursor = @cursor, expires_at = @expires, locked_until = NULL WHERE id = @id",
            cancellationToken, ("external", externalId), ("cursor", cursor), ("expires", _clock.GetUtcNow() + timeToLive), ("id", id));
    }

    /// <inheritdoc />
    /// <remarks>Deletes the record by id (whether or not it exists) and returns that id.</remarks>
    public async ValueTask<IReadOnlyList<Guid>> DiscardAsync(Guid id, CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await Execute(connection, "DELETE FROM lari_cli_sessions WHERE id = @id", cancellationToken, ("id", id));
        return [id];
    }

    /// <inheritdoc />
    /// <remarks>Deletes the tenant's record for the session key regardless of any lease and returns the ids removed.</remarks>
    public async ValueTask<IReadOnlyList<Guid>> DeleteSessionAsync(string tenantId, string sessionKey, CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        return await Ids(connection, "DELETE FROM lari_cli_sessions WHERE tenant_id = @tenant AND session_key = @key RETURNING id",
            cancellationToken, ("tenant", tenantId), ("key", sessionKey));
    }

    /// <inheritdoc />
    /// <remarks>Deletes expired records whose lease is empty or over, across all tenants, and returns their ids.</remarks>
    public async ValueTask<IReadOnlyList<Guid>> RemoveExpiredAsync(CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        return await Ids(connection,
            "DELETE FROM lari_cli_sessions WHERE expires_at <= @now AND (locked_until IS NULL OR locked_until <= @now) RETURNING id",
            cancellationToken, ("now", _clock.GetUtcNow()));
    }

    private static CliSessionRecord Read(NpgsqlDataReader reader) => new(
        reader.GetGuid(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4), reader.GetString(5),
        reader.GetString(6), reader.GetString(7), reader.IsDBNull(8) ? null : reader.GetString(8), reader.GetInt32(9),
        reader.GetFieldValue<DateTimeOffset>(10), reader.IsDBNull(11) ? null : reader.GetFieldValue<DateTimeOffset>(11));

    private static NpgsqlCommand Command(NpgsqlConnection connection, string sql, (string Name, object Value)[] parameters)
    {
        var command = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        return command;
    }

    private static async Task<int> Execute(NpgsqlConnection connection, string sql, CancellationToken cancellationToken, params (string Name, object Value)[] parameters)
    {
        await using var command = Command(connection, sql, parameters);
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<CliSessionRecord?> QueryOne(NpgsqlConnection connection, string sql, CancellationToken cancellationToken, params (string Name, object Value)[] parameters)
    {
        await using var command = Command(connection, sql, parameters);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? Read(reader) : null;
    }

    private static async Task<IReadOnlyList<Guid>> Ids(NpgsqlConnection connection, string sql, CancellationToken cancellationToken, params (string Name, object Value)[] parameters)
    {
        await using var command = Command(connection, sql, parameters);
        var ids = new List<Guid>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) ids.Add(reader.GetGuid(0));
        return ids;
    }
}
