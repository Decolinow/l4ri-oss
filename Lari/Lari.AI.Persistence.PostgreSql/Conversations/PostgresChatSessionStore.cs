using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Conversations.Domain;
using Lari.AI.Core.Conversations.Ports;
using Lari.AI.Persistence.PostgreSql.Shared;
using Npgsql;

namespace Lari.AI.Persistence.PostgreSql.Conversations;

/// <summary>
/// Durable <see cref="IChatSessionStore"/> in <c>lari_chat_sessions</c> (the session is a JSONB document under tenant, user and creation-time columns).
/// Read-modify-write changes (rename, usage increments, skill activation) run in a transaction that locks the row with <c>SELECT ... FOR UPDATE</c>, so they
/// cannot lose each other's updates. Deleting a session also deletes its messages from <c>lari_chat_messages</c>.
/// </summary>
public sealed class PostgresChatSessionStore : PostgresStoreBase, IChatSessionStore
{
    /// <summary>The update of one session's document after its row was locked: by id and tenant.</summary>
    internal const string UpdateSessionDataSql = "UPDATE lari_chat_sessions SET data = $1 WHERE id = $2 AND tenant_id = $3";

    private const string CreateTableSql = """
        CREATE TABLE IF NOT EXISTS lari_chat_sessions (
            id UUID PRIMARY KEY,
            tenant_id TEXT NOT NULL,
            user_id TEXT NULL,
            created_at TIMESTAMPTZ NOT NULL,
            data JSONB NOT NULL
        );
        CREATE INDEX IF NOT EXISTS ix_lari_chat_sessions_tenant
            ON lari_chat_sessions (tenant_id, created_at DESC);
        CREATE INDEX IF NOT EXISTS ix_lari_chat_sessions_page
            ON lari_chat_sessions (tenant_id, created_at DESC, id DESC);
        CREATE TABLE IF NOT EXISTS lari_chat_messages (
            id UUID PRIMARY KEY,
            session_id UUID NOT NULL,
            created_at TIMESTAMPTZ NOT NULL,
            data JSONB NOT NULL
        );
        """;

    /// <summary>Creates the store over the given data source; the <c>lari_chat_sessions</c> and <c>lari_chat_messages</c> tables are created on first use.</summary>
    /// <param name="dataSource">The Npgsql data source the store opens its connections from.</param>
    public PostgresChatSessionStore(NpgsqlDataSource dataSource)
        : base(dataSource, CreateTableSql)
    {
    }

    /// <inheritdoc />
    public async ValueTask<ChatSession?> GetAsync(Guid sessionId, string tenantId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT data FROM lari_chat_sessions WHERE id = $1 AND tenant_id = $2", connection)
        {
            Parameters = { new() { Value = sessionId }, new() { Value = tenantId } }
        };

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return Deserialize<ChatSession>(reader.GetString(0));
    }

    /// <inheritdoc />
    /// <remarks>Newest created first; <paramref name="since"/> and <paramref name="until"/> are both inclusive and are compared as UTC instants (any offset is accepted); negative <paramref name="limit"/> or <paramref name="offset"/> count as 0.</remarks>
    public async ValueTask<IReadOnlyList<ChatSession>> ListAsync(
        string tenantId,
        string? userId = null,
        DateTimeOffset? since = null,
        DateTimeOffset? until = null,
        int limit = 100,
        int offset = 0,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            """
            SELECT data FROM lari_chat_sessions
            WHERE tenant_id = $1
              AND ($2::text IS NULL OR user_id = $2::text)
              AND ($3::timestamptz IS NULL OR created_at >= $3::timestamptz)
              AND ($4::timestamptz IS NULL OR created_at <= $4::timestamptz)
            ORDER BY created_at DESC, id DESC
            LIMIT $5 OFFSET $6
            """,
            connection)
        {
            Parameters =
            {
                new() { Value = tenantId },
                new() { Value = (object?)userId ?? DBNull.Value },
                new() { Value = (object?)since?.UtcDateTime ?? DBNull.Value },
                new() { Value = (object?)until?.UtcDateTime ?? DBNull.Value },
                new() { Value = Math.Max(limit, 0) },
                new() { Value = Math.Max(offset, 0) }
            }
        };

        var results = new List<ChatSession>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            results.Add(Deserialize<ChatSession>(reader.GetString(0)));
        }

        return results;
    }

    /// <inheritdoc />
    /// <remarks>Keyset page of one user's sessions ordered by <c>(created_at, id)</c> descending.</remarks>
    public async ValueTask<IReadOnlyList<ChatSession>> ListUserPageAsync(
        string tenantId,
        string userId,
        UsagePageCursor? after,
        int pageSize,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(pageSize, 1);
        var sql = new System.Text.StringBuilder("SELECT data FROM lari_chat_sessions WHERE tenant_id = @tenant AND user_id = @user");
        await using var command = new NpgsqlCommand();
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("user", userId);
        if (after is not null)
        {
            // The column keeps microseconds while the session in data keeps ticks: compare on the stored precision.
            var utc = after.Timestamp.UtcDateTime;
            sql.Append(" AND (created_at, id) < (@cts, @cid)");
            command.Parameters.AddWithValue("cts", new DateTime(utc.Ticks - utc.Ticks % 10, DateTimeKind.Utc));
            command.Parameters.AddWithValue("cid", after.Id);
        }

        sql.Append(" ORDER BY created_at DESC, id DESC LIMIT @limit");
        command.Parameters.AddWithValue("limit", pageSize);
        command.CommandText = sql.ToString();
        await using var connection = await OpenConnectionAsync(cancellationToken);
        command.Connection = connection;
        var results = new List<ChatSession>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            results.Add(Deserialize<ChatSession>(reader.GetString(0)));
        }

        return results;
    }

    /// <inheritdoc />
    /// <remarks>Keyset page of one user's sessions, filtered on the pinned and archived dates of the document.</remarks>
    public async ValueTask<IReadOnlyList<ChatSession>> ListUserSectionPageAsync(
        string tenantId,
        string userId,
        bool pinned,
        bool archived,
        UsagePageCursor? after,
        int pageSize,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(pageSize, 1);
        var sql = new System.Text.StringBuilder("SELECT data FROM lari_chat_sessions WHERE tenant_id = @tenant AND user_id = @user");
        // A document stored before the dates existed has no such property, which reads as NULL too.
        sql.Append(pinned ? " AND data->>'PinnedAt' IS NOT NULL" : " AND data->>'PinnedAt' IS NULL");
        sql.Append(archived ? " AND data->>'ArchivedAt' IS NOT NULL" : " AND data->>'ArchivedAt' IS NULL");
        await using var command = new NpgsqlCommand();
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("user", userId);
        if (after is not null)
        {
            // The column keeps microseconds while the session in data keeps ticks: compare on the stored precision.
            var utc = after.Timestamp.UtcDateTime;
            sql.Append(" AND (created_at, id) < (@cts, @cid)");
            command.Parameters.AddWithValue("cts", new DateTime(utc.Ticks - utc.Ticks % 10, DateTimeKind.Utc));
            command.Parameters.AddWithValue("cid", after.Id);
        }

        sql.Append(" ORDER BY created_at DESC, id DESC LIMIT @limit");
        command.Parameters.AddWithValue("limit", pageSize);
        command.CommandText = sql.ToString();
        await using var connection = await OpenConnectionAsync(cancellationToken);
        command.Connection = connection;
        var results = new List<ChatSession>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            results.Add(Deserialize<ChatSession>(reader.GetString(0)));
        }

        return results;
    }

    /// <inheritdoc />
    /// <remarks>Row-locked read-modify-write of the two dates; returns <c>null</c> when the session does not exist for the tenant.</remarks>
    public async ValueTask<ChatSession?> SetListStateAsync(
        Guid sessionId,
        string tenantId,
        bool? pinned,
        bool? archived,
        CancellationToken cancellationToken = default)
    {
        ChatSession? changed = null;
        await MutateAsync(sessionId, tenantId, session => changed = session.WithListState(pinned, archived, DateTimeOffset.UtcNow), cancellationToken);
        return changed;
    }

    /// <inheritdoc />
    /// <remarks>Row-locked read-modify-write; returns <c>false</c> when the session does not exist for the tenant.</remarks>
    public async ValueTask<bool> SetAnswerFeedbackAsync(
        Guid sessionId,
        string tenantId,
        Guid runId,
        string? rating,
        CancellationToken cancellationToken = default)
    {
        var found = false;
        await MutateAsync(sessionId, tenantId, session =>
        {
            found = true;
            return session.WithAnswerFeedback(runId, rating);
        }, cancellationToken);
        return found;
    }

    /// <inheritdoc />
    /// <remarks>Groups the sessions created in the window (<paramref name="untilExclusive"/> exclusive) by UTC day, user and default agent id, as <c>SessionsStarted</c> rollup rows.</remarks>
    public async ValueTask<IReadOnlyList<UsageRollupRow>> CountCreatedAsync(
        string tenantId, DateTimeOffset since, DateTimeOffset untilExclusive, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            """
            SELECT (created_at AT TIME ZONE 'UTC')::date AS day,
                   COALESCE(NULLIF(btrim(user_id), ''), '') AS user_id,
                   COALESCE(data->'DefaultAgentId'->>'Value', '') AS agent_id,
                   count(*) AS sessions
            FROM lari_chat_sessions
            WHERE tenant_id = @tenant AND created_at >= @from AND created_at < @to
            GROUP BY 1, 2, 3
            """,
            connection);
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("from", since.UtcDateTime);
        command.Parameters.AddWithValue("to", untilExclusive.UtcDateTime);
        var rows = new List<UsageRollupRow>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(new UsageRollupRow(
                tenantId, reader.GetFieldValue<DateOnly>(0), UsageRollupKind.SessionsStarted,
                reader.GetString(1), reader.GetString(2), string.Empty, string.Empty,
                UsageRollupRow.NoPurpose, string.Empty, string.Empty, string.Empty,
                new UsageMeasures(Sessions: reader.GetInt64(3))));
        }

        return UsageRollupFold.Ordered(rows);
    }

    /// <inheritdoc />
    /// <remarks>Keyset paging, newest first, ordered by creation time and id descending; the cursor timestamp is truncated to the microsecond precision of the column before it is compared.</remarks>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="pageSize"/> is less than 1.</exception>
    public async ValueTask<IReadOnlyList<ChatSession>> ListPageAsync(
        string tenantId,
        DateTimeOffset? since,
        DateTimeOffset? until,
        UsagePageCursor? after,
        int pageSize,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(pageSize, 1);
        // Only the predicates that apply are written, so the planner can use (tenant_id, created_at DESC, id DESC).
        var sql = new System.Text.StringBuilder("SELECT data FROM lari_chat_sessions WHERE tenant_id = @tenant");
        await using var command = new NpgsqlCommand();
        command.Parameters.AddWithValue("tenant", tenantId);
        if (since is not null)
        {
            sql.Append(" AND created_at >= @since");
            command.Parameters.AddWithValue("since", since.Value.UtcDateTime);
        }

        if (until is not null)
        {
            sql.Append(" AND created_at <= @until");
            command.Parameters.AddWithValue("until", until.Value.UtcDateTime);
        }

        if (after is not null)
        {
            // The column keeps microseconds while the session in data keeps ticks: compare on the stored precision.
            var utc = after.Timestamp.UtcDateTime;
            sql.Append(" AND (created_at, id) < (@cts, @cid)");
            command.Parameters.AddWithValue("cts", new DateTime(utc.Ticks - utc.Ticks % 10, DateTimeKind.Utc));
            command.Parameters.AddWithValue("cid", after.Id);
        }

        sql.Append(" ORDER BY created_at DESC, id DESC LIMIT @limit");
        command.Parameters.AddWithValue("limit", pageSize);
        command.CommandText = sql.ToString();
        await using var connection = await OpenConnectionAsync(cancellationToken);
        command.Connection = connection;
        var results = new List<ChatSession>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            results.Add(Deserialize<ChatSession>(reader.GetString(0)));
        }

        return results;
    }

    /// <inheritdoc />
    /// <remarks>An <c>INSERT ... ON CONFLICT (id) DO UPDATE</c> guarded by the tenant: the update only applies when the stored row has the same tenant. The creation-time column of an existing row is not changed.</remarks>
    /// <exception cref="UnauthorizedAccessException">A session with the same id belongs to another tenant.</exception>
    public async ValueTask UpsertAsync(ChatSession session, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            """
            INSERT INTO lari_chat_sessions (id, tenant_id, user_id, created_at, data)
            VALUES ($1, $2, $3, $4, $5)
            ON CONFLICT (id)
            DO UPDATE SET user_id = EXCLUDED.user_id, data = EXCLUDED.data
            WHERE lari_chat_sessions.tenant_id = EXCLUDED.tenant_id
            """,
            connection)
        {
            Parameters =
            {
                new() { Value = session.Id },
                new() { Value = session.TenantId },
                new() { Value = (object?)session.UserId ?? DBNull.Value },
                new() { Value = session.CreatedAt.UtcDateTime },
                JsonbParameter(Serialize(session))
            }
        };

        if (await command.ExecuteNonQueryAsync(cancellationToken) == 0)
        {
            throw new UnauthorizedAccessException("The session belongs to another tenant and cannot be overwritten.");
        }
    }

    /// <inheritdoc />
    /// <remarks>One statement removes the session row of the tenant and every message of that session; nothing happens when the session does not exist for the tenant.</remarks>
    public async ValueTask DeleteAsync(Guid sessionId, string tenantId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            """
            WITH removed AS (DELETE FROM lari_chat_sessions WHERE id = $1 AND tenant_id = $2 RETURNING id)
            DELETE FROM lari_chat_messages WHERE session_id IN (SELECT id FROM removed)
            """, connection)
        {
            Parameters = { new() { Value = sessionId }, new() { Value = tenantId } }
        };

        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <inheritdoc />
    /// <remarks>Row-locked read-modify-write of the session's title; returns <c>null</c> when the session does not exist for the tenant.</remarks>
    public async ValueTask<ChatSession?> RenameAsync(
        Guid sessionId,
        string tenantId,
        string? title,
        CancellationToken cancellationToken = default)
    {
        // The same row-locked read-modify-write as IncrementUsageAsync, so a rename and a usage increment cannot lose each other.
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        ChatSession? session;
        await using (var selectCommand = new NpgsqlCommand(
            "SELECT data FROM lari_chat_sessions WHERE id = $1 AND tenant_id = $2 FOR UPDATE", connection, transaction)
        {
            Parameters = { new() { Value = sessionId }, new() { Value = tenantId } }
        })
        await using (var reader = await selectCommand.ExecuteReaderAsync(cancellationToken))
        {
            session = await reader.ReadAsync(cancellationToken)
                ? Deserialize<ChatSession>(reader.GetString(0))
                : null;
        }

        if (session is null)
        {
            await transaction.RollbackAsync(cancellationToken);
            return null;
        }

        var renamed = session with { Title = title };
        await using (var updateCommand = new NpgsqlCommand(
            UpdateSessionDataSql, connection, transaction)
        {
            Parameters = { JsonbParameter(Serialize(renamed)), new() { Value = sessionId }, new() { Value = tenantId } }
        })
        {
            await updateCommand.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return renamed;
    }

    /// <inheritdoc />
    /// <remarks>Row-locked: returns <c>AlreadyActive</c> when the same skill of the same agent is already active, <c>LimitReached</c> when <paramref name="maxActive"/> skills are already active, and <c>SessionNotFound</c> when the session does not exist for the tenant; otherwise the activation is appended.</remarks>
    public async ValueTask<SkillActivationOutcome> ActivateSkillAsync(
        Guid sessionId,
        string tenantId,
        SessionSkillActivation activation,
        int maxActive,
        CancellationToken cancellationToken = default)
    {
        var outcome = SkillActivationOutcome.SessionNotFound;
        await MutateAsync(sessionId, tenantId, session =>
        {
            if (session.ActiveSkills.Any(entry => SessionSkillMatch.Same(entry, activation.AgentId, activation.SkillKey)))
            {
                outcome = SkillActivationOutcome.AlreadyActive;
                return null;
            }

            if (session.ActiveSkills.Count >= maxActive)
            {
                outcome = SkillActivationOutcome.LimitReached;
                return null;
            }

            outcome = SkillActivationOutcome.Activated;
            return session with { ActiveSkills = [.. session.ActiveSkills, activation] };
        }, cancellationToken);
        return outcome;
    }

    /// <inheritdoc />
    /// <remarks>Row-locked; does nothing when <paramref name="skillKeys"/> is empty, the session is missing or none of the skills is active.</remarks>
    public async ValueTask RemoveActiveSkillsAsync(
        Guid sessionId,
        string tenantId,
        AgentId agentId,
        IReadOnlyCollection<string> skillKeys,
        CancellationToken cancellationToken = default)
    {
        if (skillKeys.Count == 0)
        {
            return;
        }

        await MutateAsync(sessionId, tenantId, session =>
        {
            var kept = session.ActiveSkills
                .Where(entry => !skillKeys.Any(key => SessionSkillMatch.Same(entry, agentId, key)))
                .ToList();
            return kept.Count == session.ActiveSkills.Count ? null : session with { ActiveSkills = kept };
        }, cancellationToken);
    }

    /// <summary>
    /// The row-locked read-modify-write of <see cref="IncrementUsageAsync"/> for a change that decides on the current session: the
    /// callback returns the changed session, or <c>null</c> for no change. A missing session never calls it.
    /// </summary>
    private async Task MutateAsync(
        Guid sessionId,
        string tenantId,
        Func<ChatSession, ChatSession?> change,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        ChatSession? session;
        await using (var selectCommand = new NpgsqlCommand(
            "SELECT data FROM lari_chat_sessions WHERE id = $1 AND tenant_id = $2 FOR UPDATE", connection, transaction)
        {
            Parameters = { new() { Value = sessionId }, new() { Value = tenantId } }
        })
        await using (var reader = await selectCommand.ExecuteReaderAsync(cancellationToken))
        {
            session = await reader.ReadAsync(cancellationToken)
                ? Deserialize<ChatSession>(reader.GetString(0))
                : null;
        }

        var updated = session is null ? null : change(session);
        if (updated is null)
        {
            await transaction.RollbackAsync(cancellationToken);
            return;
        }

        await using (var updateCommand = new NpgsqlCommand(
            UpdateSessionDataSql, connection, transaction)
        {
            Parameters = { JsonbParameter(Serialize(updated)), new() { Value = sessionId }, new() { Value = tenantId } }
        })
        {
            await updateCommand.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    /// <inheritdoc />
    /// <remarks>Row-locked read-modify-write: adds the delta to the session totals and to the per-model entry keyed <c>provider|modelId</c>, and replaces the currency when <paramref name="currency"/> is not <c>null</c>. Returns the updated session, or <c>null</c> when it does not exist for the tenant.</remarks>
    public async ValueTask<ChatSession?> IncrementUsageAsync(
        Guid sessionId,
        string tenantId,
        string provider,
        string modelId,
        TokenUsage usageDelta,
        decimal costDelta,
        string? currency,
        CancellationToken cancellationToken = default)
    {
        // the session is stored as a single JSONB
        // document, so there is no per-field $inc equivalent without a stored
        // procedure. SELECT ... FOR UPDATE takes a row lock for the duration of
        // the transaction, so a concurrent caller incrementing the same session
        // blocks until this transaction commits — the read-modify-write below is
        // then safe from lost updates, unlike a plain SELECT + UPDATE outside a
        // transaction would be.
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        ChatSession? session;
        await using (var selectCommand = new NpgsqlCommand(
            "SELECT data FROM lari_chat_sessions WHERE id = $1 AND tenant_id = $2 FOR UPDATE", connection, transaction)
        {
            Parameters = { new() { Value = sessionId }, new() { Value = tenantId } }
        })
        await using (var reader = await selectCommand.ExecuteReaderAsync(cancellationToken))
        {
            session = await reader.ReadAsync(cancellationToken)
                ? Deserialize<ChatSession>(reader.GetString(0))
                : null;
        }

        if (session is null)
        {
            // The reader is closed by now; rolling back while it was still open fails with "a command is already in progress".
            await transaction.RollbackAsync(cancellationToken);
            return null;
        }

        var modelKey = $"{provider}|{modelId}";
        var modelUsage = new ModelUsage(provider, modelId, usageDelta, costDelta);
        var modelBreakdown = new Dictionary<string, ModelUsage>(session.ModelUsage);
        modelBreakdown[modelKey] = modelBreakdown.TryGetValue(modelKey, out var existing)
            ? existing + modelUsage
            : modelUsage;

        var updated = session with
        {
            TotalUsage = session.TotalUsage + usageDelta,
            TotalCost = session.TotalCost + costDelta,
            Currency = currency ?? session.Currency,
            ModelUsage = modelBreakdown
        };

        await using (var updateCommand = new NpgsqlCommand(
            UpdateSessionDataSql, connection, transaction)
        {
            Parameters = { JsonbParameter(Serialize(updated)), new() { Value = sessionId }, new() { Value = tenantId } }
        })
        {
            await updateCommand.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return updated;
    }

    /// <inheritdoc />
    /// <remarks>Row-locked read-modify-write of the per-model entry keyed <c>provider|modelId</c> (created with zero usage when missing); does nothing when the session does not exist for the tenant.</remarks>
    public async ValueTask IncrementUnpricedCallsAsync(
        Guid sessionId,
        string tenantId,
        string provider,
        string modelId,
        int calls = 1,
        CancellationToken cancellationToken = default)
    {
        // Same row-locked read-modify-write as IncrementUsageAsync.
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        ChatSession? session;
        await using (var selectCommand = new NpgsqlCommand(
            "SELECT data FROM lari_chat_sessions WHERE id = $1 AND tenant_id = $2 FOR UPDATE", connection, transaction)
        {
            Parameters = { new() { Value = sessionId }, new() { Value = tenantId } }
        })
        await using (var reader = await selectCommand.ExecuteReaderAsync(cancellationToken))
        {
            session = await reader.ReadAsync(cancellationToken)
                ? Deserialize<ChatSession>(reader.GetString(0))
                : null;
        }

        if (session is null)
        {
            await transaction.RollbackAsync(cancellationToken);
            return;
        }

        var modelKey = $"{provider}|{modelId}";
        var modelBreakdown = new Dictionary<string, ModelUsage>(session.ModelUsage);
        modelBreakdown[modelKey] = modelBreakdown.TryGetValue(modelKey, out var existing)
            ? existing with { UnpricedCalls = existing.UnpricedCalls + calls }
            : new ModelUsage(provider, modelId, new TokenUsage(0, 0, 0, 0), 0m, calls);
        var updated = session with { ModelUsage = modelBreakdown };

        await using (var updateCommand = new NpgsqlCommand(
            UpdateSessionDataSql, connection, transaction)
        {
            Parameters = { JsonbParameter(Serialize(updated)), new() { Value = sessionId }, new() { Value = tenantId } }
        })
        {
            await updateCommand.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }
}
