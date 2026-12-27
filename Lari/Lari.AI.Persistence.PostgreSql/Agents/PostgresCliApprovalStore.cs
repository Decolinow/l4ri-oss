using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Persistence.PostgreSql.Shared;
using Npgsql;

namespace Lari.AI.Persistence.PostgreSql.Agents;

/// <summary>
/// Durable <see cref="ICliApprovalStore"/>. Every transition is one conditional statement, so concurrent workers cannot
/// both consume an approval, and a unique <c>live_key</c> (set only while a record is pending or approved) keeps a request
/// from ever creating a second live record for the same operation.
/// </summary>
public sealed class PostgresCliApprovalStore : PostgresStoreBase, ICliApprovalStore
{
    /// <summary>How long a finished or expired record stays readable before a later request removes it.</summary>
    public static readonly TimeSpan Retention = TimeSpan.FromDays(7);

    private const string CreateTableSql = """
        CREATE TABLE IF NOT EXISTS lari_cli_approvals (
            id UUID PRIMARY KEY,
            tenant_id TEXT NOT NULL,
            user_id TEXT NOT NULL,
            session_key TEXT NOT NULL,
            operation TEXT NOT NULL,
            arguments_hash TEXT NOT NULL,
            summary TEXT NOT NULL,
            state TEXT NOT NULL,
            created_at TIMESTAMPTZ NOT NULL,
            expires_at TIMESTAMPTZ NOT NULL,
            decided_by TEXT NULL,
            live_key TEXT NULL,
            run_id UUID NULL
        );
        ALTER TABLE lari_cli_approvals ADD COLUMN IF NOT EXISTS run_id UUID NULL;
        CREATE UNIQUE INDEX IF NOT EXISTS ux_lari_cli_approvals_live ON lari_cli_approvals (live_key);
        CREATE INDEX IF NOT EXISTS ix_lari_cli_approvals_tenant ON lari_cli_approvals (tenant_id, created_at DESC);
        """;

    private const string Columns = "id, tenant_id, user_id, session_key, operation, arguments_hash, summary, state, created_at, expires_at, decided_by, run_id";

    private readonly TimeProvider _clock;

    /// <summary>Creates the store over the given data source; the <c>lari_cli_approvals</c> table is created on first use.</summary>
    /// <param name="dataSource">The Npgsql data source the store opens its connections from.</param>
    /// <param name="clock">Time source for expiry decisions; <see cref="TimeProvider.System"/> when <c>null</c>.</param>
    public PostgresCliApprovalStore(NpgsqlDataSource dataSource, TimeProvider? clock = null)
        : base(dataSource, CreateTableSql) => _clock = clock ?? TimeProvider.System;

    /// <inheritdoc />
    /// <remarks>
    /// First expires a still-live record of the same operation whose time passed and deletes records expired longer than <see cref="Retention"/> ago.
    /// Then it inserts a <c>Pending</c> record keyed by a live key built from tenant, user, session, operation and arguments hash; when a live
    /// record already exists (unique <c>live_key</c>) that record is returned instead of a second one. The insert and lookup are retried up to three times.
    /// </remarks>
    /// <exception cref="InvalidOperationException">No live record could be created or found after three conflicting attempts.</exception>
    public async ValueTask<CliApprovalRecord> RequestAsync(
        string tenantId, string userId, string sessionKey, string operation, string argumentsHash, string summary,
        TimeSpan timeToLive, CancellationToken cancellationToken, Guid? runId = null)
    {
        var liveKey = LiveKeyOf(tenantId, userId, sessionKey, operation, argumentsHash);
        var now = _clock.GetUtcNow();
        await using var connection = await OpenConnectionAsync(cancellationToken);

        // Retire a record that expired while still pending/approved (it would block the unique key), and drop old history.
        await Execute(connection,
            "UPDATE lari_cli_approvals SET state = 'Expired', live_key = NULL WHERE live_key = @key AND expires_at <= @now",
            cancellationToken, ("key", liveKey), ("now", now));
        await Execute(connection, "DELETE FROM lari_cli_approvals WHERE expires_at < @cutoff", cancellationToken, ("cutoff", now - Retention));

        for (var attempt = 0; attempt < 3; attempt++)
        {
            var inserted = await QueryOne(connection,
                $"""
                INSERT INTO lari_cli_approvals (id, tenant_id, user_id, session_key, operation, arguments_hash, summary, state, created_at, expires_at, live_key, run_id)
                VALUES (@id, @tenant, @user, @session, @operation, @hash, @summary, 'Pending', @now, @expires, @key, @run)
                ON CONFLICT (live_key) DO NOTHING
                RETURNING {Columns}
                """,
                cancellationToken, ("id", Guid.NewGuid()), ("tenant", tenantId), ("user", userId), ("session", sessionKey),
                ("operation", operation), ("hash", argumentsHash), ("summary", summary), ("now", now), ("expires", now + timeToLive), ("key", liveKey), ("run", (object?)runId ?? DBNull.Value));
            if (inserted is not null) return inserted;

            var existing = await QueryOne(connection, $"SELECT {Columns} FROM lari_cli_approvals WHERE live_key = @key", cancellationToken, ("key", liveKey));
            if (existing is not null) return existing;
        }
        throw new InvalidOperationException("Could not create or find the live approval after repeated conflicts.");
    }

    /// <inheritdoc />
    /// <remarks>A single conditional update that moves an <c>Approved</c>, unexpired live record to <c>Consumed</c> and frees its live key, so concurrent callers cannot both succeed.</remarks>
    public async ValueTask<bool> TryConsumeAsync(
        string tenantId, string userId, string sessionKey, string operation, string argumentsHash, CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        var consumed = await QueryOne(connection,
            $"""
            UPDATE lari_cli_approvals SET state = 'Consumed', live_key = NULL
            WHERE live_key = @key AND state = 'Approved' AND expires_at > @now
            RETURNING {Columns}
            """,
            cancellationToken, ("key", LiveKeyOf(tenantId, userId, sessionKey, operation, argumentsHash)), ("now", _clock.GetUtcNow()));
        return consumed is not null;
    }

    /// <inheritdoc />
    /// <remarks>Only a <c>Pending</c>, unexpired record of the tenant can be decided; rejecting frees the live key, approving keeps it. Returns <c>null</c> when no record matched.</remarks>
    public async ValueTask<CliApprovalRecord?> DecideAsync(Guid id, string tenantId, bool approve, string decidedBy, CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        return await QueryOne(connection,
            $"""
            UPDATE lari_cli_approvals
            SET state = @state, decided_by = @by, live_key = CASE WHEN @approve THEN live_key ELSE NULL END
            WHERE id = @id AND tenant_id = @tenant AND state = 'Pending' AND expires_at > @now
            RETURNING {Columns}
            """,
            cancellationToken, ("state", approve ? "Approved" : "Rejected"), ("by", decidedBy), ("approve", approve), ("id", id),
            ("tenant", tenantId), ("now", _clock.GetUtcNow()));
    }

    /// <inheritdoc />
    /// <remarks>Applies to <c>Pending</c> or <c>Approved</c> records of the tenant that have not expired, freeing the live key. Returns <c>null</c> when no record matched.</remarks>
    public async ValueTask<CliApprovalRecord?> RevokeAsync(Guid id, string tenantId, string revokedBy, CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        return await QueryOne(connection,
            $"""
            UPDATE lari_cli_approvals SET state = 'Revoked', decided_by = @by, live_key = NULL
            WHERE id = @id AND tenant_id = @tenant AND state IN ('Pending', 'Approved') AND expires_at > @now
            RETURNING {Columns}
            """,
            cancellationToken, ("by", revokedBy), ("id", id), ("tenant", tenantId), ("now", _clock.GetUtcNow()));
    }

    /// <inheritdoc />
    public async ValueTask<CliApprovalRecord?> GetAsync(Guid id, string tenantId, CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        return await QueryOne(connection, $"SELECT {Columns} FROM lari_cli_approvals WHERE id = @id AND tenant_id = @tenant",
            cancellationToken, ("id", id), ("tenant", tenantId));
    }

    /// <inheritdoc />
    /// <remarks>Newest first, at most 1000 records. A record whose state is still <c>Pending</c> or <c>Approved</c> but whose expiry has passed is reported as <c>Expired</c>.</remarks>
    public async ValueTask<IReadOnlyList<CliApprovalRecord>> ListAsync(string tenantId, string? userId, CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            $"SELECT {Columns} FROM lari_cli_approvals WHERE tenant_id = @tenant AND (@user::text IS NULL OR user_id = @user) ORDER BY created_at DESC LIMIT 1000",
            connection);
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("user", (object?)userId ?? DBNull.Value);
        var list = new List<CliApprovalRecord>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) list.Add(Read(reader));
        return list;
    }

    // One field identifies the live record of an operation; tenant, user and session are part of it so isolation holds.
    private static string LiveKeyOf(string tenant, string user, string session, string operation, string hash) =>
        string.Join('\u001f', tenant, user, session, operation, hash);

    private CliApprovalRecord Read(NpgsqlDataReader reader)
    {
        var state = Enum.Parse<CliApprovalState>(reader.GetString(7));
        var expires = reader.GetFieldValue<DateTimeOffset>(9);
        if (state is CliApprovalState.Pending or CliApprovalState.Approved && _clock.GetUtcNow() >= expires) state = CliApprovalState.Expired;
        return new CliApprovalRecord(reader.GetGuid(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4),
            reader.GetString(5), reader.GetString(6), state, reader.GetFieldValue<DateTimeOffset>(8), expires,
            reader.IsDBNull(10) ? null : reader.GetString(10), reader.IsDBNull(11) ? null : reader.GetGuid(11));
    }

    private static async Task Execute(NpgsqlConnection connection, string sql, CancellationToken cancellationToken, params (string Name, object Value)[] parameters)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task<CliApprovalRecord?> QueryOne(NpgsqlConnection connection, string sql, CancellationToken cancellationToken, params (string Name, object Value)[] parameters)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? Read(reader) : null;
    }
}
