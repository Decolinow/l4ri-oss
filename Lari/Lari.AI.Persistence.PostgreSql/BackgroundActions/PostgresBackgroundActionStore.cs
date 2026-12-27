using Lari.AI.Core.Identity.Ports;
using System.Text;
using Lari.AI.Core.BackgroundActions.Domain;
using Lari.AI.Core.BackgroundActions.Ports;
using Lari.AI.Persistence.PostgreSql.Shared;
using Npgsql;

namespace Lari.AI.Persistence.PostgreSql.BackgroundActions;

/// <summary>
/// Durable <see cref="IBackgroundActionStore"/> in <c>lari_background_actions</c>. The action is a JSONB document under the columns the queue,
/// the sweeps and the screens filter on. An update is a single <c>UPDATE ... WHERE version = @expected</c>, so two replicas racing for one
/// action cannot both win; the unique index on (tenant, idempotency key) makes a replayed tool call return the same action. The
/// requested time is kept to the microsecond a column holds, so a page cursor compares exactly.
/// </summary>
public sealed class PostgresBackgroundActionStore : PostgresStoreBase, IBackgroundActionStore
{
    private const string CreateTableSql = """
        CREATE TABLE IF NOT EXISTS lari_background_actions (
            id TEXT PRIMARY KEY,
            tenant_id TEXT NOT NULL,
            user_id TEXT NOT NULL,
            agent_id UUID NOT NULL,
            run_id UUID NOT NULL,
            session_id TEXT NULL,
            tool_name TEXT NOT NULL,
            status INT NOT NULL,
            requested_at TIMESTAMPTZ NOT NULL,
            expires_at TIMESTAMPTZ NOT NULL,
            idempotency_key TEXT NOT NULL,
            version BIGINT NOT NULL,
            next_attempt_at TIMESTAMPTZ NULL,
            lease_expires_at TIMESTAMPTZ NULL,
            retain_until TIMESTAMPTZ NULL,
            decided_at TIMESTAMPTZ NULL,
            action_json JSONB NOT NULL
        );
        ALTER TABLE lari_background_actions ADD COLUMN IF NOT EXISTS decided_at TIMESTAMPTZ NULL;
        CREATE UNIQUE INDEX IF NOT EXISTS ux_lari_bga_idempotency ON lari_background_actions (tenant_id, idempotency_key);
        CREATE INDEX IF NOT EXISTS ix_lari_bga_tenant_status ON lari_background_actions (tenant_id, status, requested_at DESC);
        CREATE INDEX IF NOT EXISTS ix_lari_bga_tenant_agent_user ON lari_background_actions (tenant_id, agent_id, user_id, requested_at DESC);
        CREATE INDEX IF NOT EXISTS ix_lari_bga_claimable ON lari_background_actions (status, next_attempt_at);
        CREATE INDEX IF NOT EXISTS ix_lari_bga_lease ON lari_background_actions (status, lease_expires_at);
        CREATE INDEX IF NOT EXISTS ix_lari_bga_expiry ON lari_background_actions (status, expires_at);
        CREATE INDEX IF NOT EXISTS ix_lari_bga_status_requested ON lari_background_actions (status, requested_at);
        CREATE INDEX IF NOT EXISTS ix_lari_bga_retention ON lari_background_actions (retain_until) WHERE retain_until IS NOT NULL;
        """;

    private const string Columns = "id, tenant_id, user_id, agent_id, run_id, session_id, tool_name, status, requested_at, expires_at, idempotency_key, version, next_attempt_at, lease_expires_at, retain_until, decided_at, action_json";

    /// <summary>Creates the store over the given data source; the <c>lari_background_actions</c> table and its indexes are created on first use.</summary>
    /// <param name="dataSource">The Npgsql data source the store opens its connections from.</param>
    public PostgresBackgroundActionStore(NpgsqlDataSource dataSource) : base(dataSource, CreateTableSql) { }

    private readonly IUserAccessStore? _users;

    /// <summary>Creates a store that also keeps the display names the people have in <paramref name="users"/>.</summary>
    /// <param name="dataSource">The Npgsql data source the store opens its connections from.</param>
    /// <param name="users">Where the display names are read from.</param>
    public PostgresBackgroundActionStore(NpgsqlDataSource dataSource, IUserAccessStore users) : this(dataSource) => _users = users;

    /// <inheritdoc />
    public async ValueTask<long> ForgetActorNameAsync(string tenantId, string userId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        long changed = 0;
        foreach (var sql in new[]
        {
            "UPDATE lari_background_actions SET action_json = action_json - 'UserName' WHERE tenant_id = @tenant AND user_id = @user AND action_json->>'UserName' IS NOT NULL",
            "UPDATE lari_background_actions SET action_json = action_json - 'DecidedByName' WHERE tenant_id = @tenant AND action_json->>'DecidedBy' = @user AND action_json->>'DecidedByName' IS NOT NULL"
        })
        {
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("tenant", tenantId);
            command.Parameters.AddWithValue("user", userId);
            changed += await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        return changed;
    }

    /// <inheritdoc />
    /// <remarks>
    /// Stores the action with <c>Version</c> 1 and the requested time truncated to microseconds. An <c>INSERT ... ON CONFLICT (tenant_id, idempotency_key) DO NOTHING</c>
    /// decides the race: the loser gets the action already stored under that key with <c>Created</c> false.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="action"/> is <c>null</c>.</exception>
    /// <exception cref="InvalidOperationException">The insert was skipped but no action with the idempotency key could be read back.</exception>
    public async ValueTask<(BackgroundAction Action, bool Created)> CreateIfAbsentAsync(
        BackgroundAction action, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(action);
        action = await action.WithActorNamesAsync(_users, cancellationToken).ConfigureAwait(false);
        var stored = action with { Version = 1, RequestedAt = ToMicroseconds(action.RequestedAt) };
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using (var insert = new NpgsqlCommand(
            $"INSERT INTO lari_background_actions ({Columns}) VALUES (@id, @tenant, @user, @agent, @run, @session, @tool, @status, @requested, @expires, @key, @version, @next, @lease, @retain, @decided, @json) "
            + "ON CONFLICT (tenant_id, idempotency_key) DO NOTHING",
            connection))
        {
            AddRowParameters(insert, stored);
            if (await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1)
            {
                return (stored, true);
            }
        }

        await using var select = new NpgsqlCommand(
            "SELECT action_json FROM lari_background_actions WHERE tenant_id = @tenant AND idempotency_key = @key", connection);
        select.Parameters.AddWithValue("tenant", stored.TenantId);
        select.Parameters.AddWithValue("key", stored.IdempotencyKey);
        var json = await select.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string
            ?? throw new InvalidOperationException("The background action could not be created and no action with its idempotency key exists.");
        return (Deserialize<BackgroundAction>(json), false);
    }

    /// <inheritdoc />
    /// <remarks>
    /// Runs in one transaction under a per-tenant advisory lock, so replicas cannot both pass the counts. It first returns an existing action
    /// with the same idempotency key as an admitted replay, then checks, in order, the active actions of the user, the active actions of the
    /// tenant and (when configured) the pending-approval actions of the user, and rejects with the first limit hit (the action returned
    /// on rejection is the one passed in). Otherwise it inserts the action with <c>Version</c> 1.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="action"/> or <paramref name="limits"/> is <c>null</c>.</exception>
    public async ValueTask<BackgroundActionAdmission> CreateWithinLimitsAsync(
        BackgroundAction action, BackgroundActionLimits limits, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(action);
        ArgumentNullException.ThrowIfNull(limits);
        action = await action.WithActorNamesAsync(_users, cancellationToken).ConfigureAwait(false);
        var stored = action with { Version = 1, RequestedAt = ToMicroseconds(action.RequestedAt) };
        var active = limits.ActiveStatuses.Select(s => (int)s).ToArray();
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        // One lock per tenant for the few milliseconds of the check and the insert: two replicas cannot both pass the count.
        await using (var gate = new NpgsqlCommand("SELECT pg_advisory_xact_lock(hashtextextended(@tenant, 0))", connection, transaction))
        {
            gate.Parameters.AddWithValue("tenant", stored.TenantId);
            await gate.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await using (var replay = new NpgsqlCommand(
            "SELECT action_json FROM lari_background_actions WHERE tenant_id = @tenant AND idempotency_key = @key", connection, transaction))
        {
            replay.Parameters.AddWithValue("tenant", stored.TenantId);
            replay.Parameters.AddWithValue("key", stored.IdempotencyKey);
            if (await replay.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is string existing)
            {
                return new BackgroundActionAdmission(Deserialize<BackgroundAction>(existing), false, BackgroundActionLimit.None);
            }
        }

        if (await CountAsync("AND user_id = @user AND status = ANY(@statuses)", active) >= limits.MaxActivePerUser)
        {
            return new BackgroundActionAdmission(action, false, BackgroundActionLimit.ActivePerUser);
        }

        if (await CountAsync("AND status = ANY(@statuses)", active) >= limits.MaxActivePerTenant)
        {
            return new BackgroundActionAdmission(action, false, BackgroundActionLimit.ActivePerTenant);
        }

        if (limits.MaxPendingPerUser is { } maxPending
            && await CountAsync("AND user_id = @user AND status = ANY(@statuses)", [(int)BackgroundActionStatus.PendingApproval]) >= maxPending)
        {
            return new BackgroundActionAdmission(action, false, BackgroundActionLimit.PendingPerUser);
        }

        await using (var insert = new NpgsqlCommand(
            $"INSERT INTO lari_background_actions ({Columns}) VALUES (@id, @tenant, @user, @agent, @run, @session, @tool, @status, @requested, @expires, @key, @version, @next, @lease, @retain, @decided, @json)",
            connection, transaction))
        {
            AddRowParameters(insert, stored);
            await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new BackgroundActionAdmission(stored, true, BackgroundActionLimit.None);

        async Task<long> CountAsync(string filter, int[] statuses)
        {
            await using var count = new NpgsqlCommand(
                $"SELECT count(*) FROM lari_background_actions WHERE tenant_id = @tenant {filter}", connection, transaction);
            count.Parameters.AddWithValue("tenant", stored.TenantId);
            count.Parameters.AddWithValue("user", stored.UserId);
            count.Parameters.AddWithValue("statuses", statuses);
            return Convert.ToInt64(await count.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false));
        }
    }

    /// <inheritdoc />
    public async ValueTask<BackgroundAction?> GetAsync(string tenantId, string actionId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand("SELECT action_json FROM lari_background_actions WHERE id = @id AND tenant_id = @tenant", connection);
        command.Parameters.AddWithValue("id", actionId);
        command.Parameters.AddWithValue("tenant", tenantId);
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is string json ? Deserialize<BackgroundAction>(json) : null;
    }

    /// <inheritdoc />
    /// <remarks>Returns 0 without querying when <paramref name="statuses"/> is empty.</remarks>
    /// <exception cref="ArgumentNullException"><paramref name="statuses"/> is <c>null</c>.</exception>
    public async ValueTask<int> CountByStatusAsync(string tenantId, IReadOnlyList<BackgroundActionStatus> statuses, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(statuses);
        if (statuses.Count == 0) return 0;
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(
            "SELECT count(*) FROM lari_background_actions WHERE tenant_id = @tenant AND status = ANY(@statuses)", connection);
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("statuses", statuses.Select(s => (int)s).ToArray());
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false));
    }

    /// <inheritdoc />
    /// <remarks>
    /// Always scoped to the tenant of the query, with optional filters on user, agent, run, session, tool name (case-insensitive), statuses and
    /// requested time. Ordered newest requested first with the id as tiebreaker (<c>C</c> collation); a decodable cursor continues after the
    /// last row of the previous page, and <c>Offset</c> (never negative) and the effective limit page the result.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="query"/> is <c>null</c>.</exception>
    public async ValueTask<IReadOnlyList<BackgroundAction>> ListAsync(BackgroundActionQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand { Connection = connection };
        var sql = new StringBuilder("SELECT action_json FROM lari_background_actions WHERE tenant_id = @tenant");
        command.Parameters.AddWithValue("tenant", query.TenantId);
        if (query.UserId is not null)
        {
            sql.Append(" AND user_id = @user");
            command.Parameters.AddWithValue("user", query.UserId);
        }

        if (query.AgentId is { } agentId)
        {
            sql.Append(" AND agent_id = @agent");
            command.Parameters.AddWithValue("agent", agentId);
        }

        if (query.RunId is { } runId)
        {
            sql.Append(" AND run_id = @run");
            command.Parameters.AddWithValue("run", runId);
        }

        if (query.SessionId is not null)
        {
            sql.Append(" AND session_id = @session");
            command.Parameters.AddWithValue("session", query.SessionId);
        }

        if (query.ToolNameFilter is { } toolName)
        {
            sql.Append(" AND lower(tool_name) = lower(@tool)");
            command.Parameters.AddWithValue("tool", toolName);
        }

        if (query.Statuses is { Count: > 0 } statuses)
        {
            sql.Append(" AND status = ANY(@statuses)");
            command.Parameters.AddWithValue("statuses", statuses.Select(s => (int)s).ToArray());
        }

        if (query.Since is { } since)
        {
            sql.Append(" AND requested_at >= @since");
            command.Parameters.AddWithValue("since", since.UtcDateTime);
        }

        if (BackgroundActionCursor.TryDecode(query.Cursor, out var cursorAt, out var cursorId))
        {
            sql.Append(" AND (requested_at < @cursorAt OR (requested_at = @cursorAt AND id COLLATE \"C\" < @cursorId COLLATE \"C\"))");
            command.Parameters.AddWithValue("cursorAt", ToMicroseconds(cursorAt).UtcDateTime);
            command.Parameters.AddWithValue("cursorId", cursorId);
        }

        sql.Append(" ORDER BY requested_at DESC, id COLLATE \"C\" DESC OFFSET @offset LIMIT @limit");
        command.Parameters.AddWithValue("offset", Math.Max(0, query.Offset));
        command.Parameters.AddWithValue("limit", query.EffectiveLimit);
        command.CommandText = sql.ToString();
        return await ReadActionsAsync(command, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <remarks>Optimistic concurrency: one <c>UPDATE</c> guarded by <c>version = expectedVersion</c>. On success the stored action has <c>Version</c> <c>expectedVersion + 1</c>; <c>null</c> means no row matched the id, tenant and version.</remarks>
    /// <exception cref="ArgumentNullException"><paramref name="next"/> is <c>null</c>.</exception>
    public async ValueTask<BackgroundAction?> TryUpdateAsync(BackgroundAction next, long expectedVersion, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(next);
        next = await next.WithActorNamesAsync(_users, cancellationToken).ConfigureAwait(false);
        var stored = next with { Version = expectedVersion + 1 };
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(
            """
            UPDATE lari_background_actions SET
                user_id = @user, agent_id = @agent, run_id = @run, session_id = @session, tool_name = @tool, status = @status,
                requested_at = @requested, expires_at = @expires, idempotency_key = @key, version = @version,
                next_attempt_at = @next, lease_expires_at = @lease, retain_until = @retain, decided_at = @decided, action_json = @json
            WHERE id = @id AND tenant_id = @tenant AND version = @expected
            """,
            connection);
        AddRowParameters(command, stored);
        command.Parameters.AddWithValue("expected", expectedVersion);
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1 ? stored : null;
    }

    /// <inheritdoc />
    /// <remarks>Actions in status <c>Approved</c> whose next attempt is empty or not after <paramref name="now"/>, ordered by next attempt (falling back to decision then request time) and id; <paramref name="limit"/> is raised to at least 1. Not tenant-scoped.</remarks>
    public ValueTask<IReadOnlyList<BackgroundAction>> ListClaimableAsync(DateTimeOffset now, int limit, CancellationToken cancellationToken = default)
        => QueryAsync(
            "status = @status AND (next_attempt_at IS NULL OR next_attempt_at <= @now) ORDER BY COALESCE(next_attempt_at, decided_at, requested_at), id COLLATE \"C\"",
            BackgroundActionStatus.Approved, now, limit, cancellationToken);

    /// <inheritdoc />
    /// <remarks>Actions in status <c>Running</c> whose lease expired before <paramref name="now"/>, oldest lease first; <paramref name="limit"/> is raised to at least 1. Not tenant-scoped.</remarks>
    public ValueTask<IReadOnlyList<BackgroundAction>> ListStaleRunningAsync(DateTimeOffset now, int limit, CancellationToken cancellationToken = default)
        => QueryAsync(
            "status = @status AND lease_expires_at IS NOT NULL AND lease_expires_at < @now ORDER BY lease_expires_at",
            BackgroundActionStatus.Running, now, limit, cancellationToken);

    /// <inheritdoc />
    /// <remarks>Actions in status <c>PendingApproval</c> whose expiry is not after <paramref name="now"/>, oldest expiry first; <paramref name="limit"/> is raised to at least 1. Not tenant-scoped.</remarks>
    public ValueTask<IReadOnlyList<BackgroundAction>> ListExpiredPendingAsync(DateTimeOffset now, int limit, CancellationToken cancellationToken = default)
        => QueryAsync(
            "status = @status AND expires_at <= @now ORDER BY expires_at",
            BackgroundActionStatus.PendingApproval, now, limit, cancellationToken);

    /// <inheritdoc />
    /// <remarks>The earliest requested time among <c>PendingApproval</c> actions of every tenant, or <c>null</c> when there are none.</remarks>
    public async ValueTask<DateTimeOffset?> GetOldestPendingAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(
            "SELECT requested_at FROM lari_background_actions WHERE status = @status ORDER BY requested_at LIMIT 1",
            connection);
        command.Parameters.AddWithValue("status", (int)BackgroundActionStatus.PendingApproval);
        var value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return value is DateTime requested ? new DateTimeOffset(DateTime.SpecifyKind(requested, DateTimeKind.Utc)) : null;
    }

    /// <inheritdoc />
    /// <remarks>Deletes at most <paramref name="limit"/> actions (raised to at least 1) whose <c>retain_until</c> is set and not after <paramref name="now"/>, oldest first, across all tenants.</remarks>
    public async ValueTask<int> DeleteRetentionExpiredAsync(DateTimeOffset now, int limit, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(
            "DELETE FROM lari_background_actions WHERE id IN (SELECT id FROM lari_background_actions WHERE retain_until IS NOT NULL AND retain_until <= @now ORDER BY retain_until LIMIT @limit)",
            connection);
        command.Parameters.AddWithValue("now", now.UtcDateTime);
        command.Parameters.AddWithValue("limit", Math.Max(1, limit));
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<IReadOnlyList<BackgroundAction>> QueryAsync(
        string where, BackgroundActionStatus status, DateTimeOffset now, int limit, CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand($"SELECT action_json FROM lari_background_actions WHERE {where} LIMIT @limit", connection);
        command.Parameters.AddWithValue("status", (int)status);
        command.Parameters.AddWithValue("now", now.UtcDateTime);
        command.Parameters.AddWithValue("limit", Math.Max(1, limit));
        return await ReadActionsAsync(command, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<IReadOnlyList<BackgroundAction>> ReadActionsAsync(NpgsqlCommand command, CancellationToken cancellationToken)
    {
        var actions = new List<BackgroundAction>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            actions.Add(Deserialize<BackgroundAction>(reader.GetString(0)));
        }

        return actions;
    }

    private static void AddRowParameters(NpgsqlCommand command, BackgroundAction action)
    {
        command.Parameters.AddWithValue("id", action.Id);
        command.Parameters.AddWithValue("tenant", action.TenantId);
        command.Parameters.AddWithValue("user", action.UserId);
        command.Parameters.AddWithValue("agent", action.AgentId);
        command.Parameters.AddWithValue("run", action.RunId);
        command.Parameters.AddWithValue("session", (object?)action.SessionId ?? DBNull.Value);
        command.Parameters.AddWithValue("tool", action.ToolName);
        command.Parameters.AddWithValue("status", (int)action.Status);
        command.Parameters.AddWithValue("requested", action.RequestedAt.UtcDateTime);
        command.Parameters.AddWithValue("expires", action.ExpiresAt.UtcDateTime);
        command.Parameters.AddWithValue("key", action.IdempotencyKey);
        command.Parameters.AddWithValue("version", action.Version);
        command.Parameters.AddWithValue("next", (object?)action.NextAttemptAt?.UtcDateTime ?? DBNull.Value);
        command.Parameters.AddWithValue("lease", (object?)action.LeaseExpiresAt?.UtcDateTime ?? DBNull.Value);
        command.Parameters.AddWithValue("retain", (object?)action.RetainUntil?.UtcDateTime ?? DBNull.Value);
        command.Parameters.AddWithValue("decided", (object?)action.DecidedAt?.UtcDateTime ?? DBNull.Value);
        var json = JsonbParameter(Serialize(action));
        json.ParameterName = "json";
        command.Parameters.Add(json);
    }

    private static DateTimeOffset ToMicroseconds(DateTimeOffset value)
    {
        var utc = value.UtcDateTime;
        return new DateTimeOffset(utc.Ticks - utc.Ticks % 10, TimeSpan.Zero);
    }
}
