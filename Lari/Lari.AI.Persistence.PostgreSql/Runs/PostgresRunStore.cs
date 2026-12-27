using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Identity;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Persistence.PostgreSql.Shared;
using Npgsql;

namespace Lari.AI.Persistence.PostgreSql.Runs;

/// <summary>
/// Durable <see cref="IRunStore"/>. Every mutation runs in a transaction that locks the run row (<c>FOR UPDATE</c>), so state
/// transitions and the approval decision are compare-and-set across API replicas, exactly like the Mongo conditional updates.
/// </summary>
public sealed class PostgresRunStore : PostgresStoreBase, IRunStore
{
    private const string CreateTableSql = """
        CREATE TABLE IF NOT EXISTS lari_agent_runs (
            id UUID PRIMARY KEY,
            tenant_id TEXT NOT NULL,
            state TEXT NOT NULL,
            created_at TIMESTAMPTZ NOT NULL,
            last_heartbeat_at TIMESTAMPTZ NULL,
            data JSONB NOT NULL
        );
        CREATE INDEX IF NOT EXISTS ix_lari_agent_runs_stale ON lari_agent_runs (state, last_heartbeat_at);
        DROP INDEX IF EXISTS ix_lari_agent_runs_owner_recent;
        DROP INDEX IF EXISTS ix_lari_agent_runs_tenant_created;
        CREATE INDEX IF NOT EXISTS ix_lari_agent_runs_tenant_created_id ON lari_agent_runs (tenant_id, created_at DESC, id DESC);
        CREATE INDEX IF NOT EXISTS ix_lari_agent_runs_tenant_owner_created ON lari_agent_runs (tenant_id, (data->>'UserId'), created_at DESC, id DESC);
        CREATE INDEX IF NOT EXISTS ix_lari_agent_runs_tenant_agent_created ON lari_agent_runs (tenant_id, (data->'AgentId'->>'Value'), created_at DESC);
        CREATE INDEX IF NOT EXISTS ix_lari_agent_runs_tenant_agentname_created ON lari_agent_runs (tenant_id, (data->>'AgentName'), created_at DESC);
        CREATE INDEX IF NOT EXISTS ix_lari_agent_runs_tenant_state_created ON lari_agent_runs (tenant_id, state, created_at DESC);
        CREATE INDEX IF NOT EXISTS ix_lari_agent_runs_tenant_session ON lari_agent_runs (tenant_id, (data->>'SessionId'));
        CREATE INDEX IF NOT EXISTS ix_lari_agent_runs_tenant_parent ON lari_agent_runs (tenant_id, (data->'ParentRunId'->>'Value'));
        DO $$
        BEGIN
            CREATE EXTENSION IF NOT EXISTS pg_trgm;
            CREATE INDEX IF NOT EXISTS ix_lari_agent_runs_preview_trgm ON lari_agent_runs USING GIN ((data->>'InputPreview') gin_trgm_ops);
        EXCEPTION WHEN OTHERS THEN
            RAISE NOTICE 'pg_trgm is not available (%): the run history text search reads the filtered rows without a trigram index.', SQLERRM;
        END $$;
        CREATE TABLE IF NOT EXISTS lari_run_steps (
            id UUID PRIMARY KEY,
            sequence INT NOT NULL,
            data JSONB NOT NULL
        );
        """;

    /// <summary>Creates the store over the given data source; the <c>lari_agent_runs</c> and <c>lari_run_steps</c> tables and their indexes are created is created on first use.</summary>
    /// <param name="dataSource">The Npgsql data source the store opens its connections from.</param>
    public PostgresRunStore(NpgsqlDataSource dataSource) : base(dataSource, CreateTableSql) { }

    private readonly IUserAccessStore? _users;

    /// <summary>Creates the store so that each run also keeps the display name its user has in <paramref name="users"/>.</summary>
    /// <param name="dataSource">The Npgsql data source the store opens its connections from.</param>
    /// <param name="users">Where the display names are read from.</param>
    public PostgresRunStore(NpgsqlDataSource dataSource, IUserAccessStore users) : this(dataSource) => _users = users;

    /// <inheritdoc />
    public async ValueTask<long> ForgetActorNameAsync(string tenantId, string userId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "UPDATE lari_agent_runs SET data = data - 'UserName' WHERE tenant_id = @tenant AND data->>'UserId' = @user AND data->>'UserName' IS NOT NULL",
            connection);
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("user", userId);
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <inheritdoc />
    /// <remarks>A plain insert; an existing run id makes the database error propagate.</remarks>
    public async ValueTask CreateAsync(AgentRun run, CancellationToken cancellationToken = default)
    {
        run = run with { UserName = run.UserName ?? await ActorDisplayName.ResolveAsync(_users, run.TenantId, run.UserId, cancellationToken) };
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "INSERT INTO lari_agent_runs (id, tenant_id, state, created_at, last_heartbeat_at, data) VALUES (@id, @tenant, @state, @created, @beat, @data)",
            connection);
        Bind(command, run);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <inheritdoc />
    /// <remarks>Matched by id and exact tenant id.</remarks>
    public async ValueTask<AgentRun?> GetAsync(AgentRunId runId, string tenantId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand("SELECT data FROM lari_agent_runs WHERE id = @id AND tenant_id = @tenant", connection);
        command.Parameters.AddWithValue("id", runId.Value);
        command.Parameters.AddWithValue("tenant", tenantId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? Deserialize<AgentRun>(reader.GetString(0)) : null;
    }

    /// <inheritdoc />
    /// <remarks>Keyset paging: the query is built by <c>PostgresRunSearch</c> for one row more than the effective limit, which proves that another page exists, and the next cursor is built from the sort key columns of the last row of the page. The optional count is capped (exact or estimate) by the query.</remarks>
    /// <exception cref="ArgumentNullException"><paramref name="query"/> is <c>null</c>.</exception>
    public async ValueTask<RunSearchPage> SearchAsync(RunSearchQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        query.Validate();

        var limit = query.EffectiveLimit;
        await using var connection = await OpenConnectionAsync(cancellationToken);

        var (sql, parameters) = PostgresRunSearch.Page(query, limit + 1);
        // The page asks for one row more than the limit: its presence proves another page exists. The cursor is built from the sort key columns
        // of the last row of the page (the stored values, which are what the keyset predicate compares), not from the document.
        var rows = new List<(AgentRun Run, RunSearchCursor Position)>();
        await using (var command = new NpgsqlCommand(sql, connection))
        {
            Bind(command, parameters);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var createdAt = DateTime.SpecifyKind(reader.GetDateTime(1), DateTimeKind.Utc);
                var duration = reader.GetInt64(3);
                rows.Add((
                    Deserialize<AgentRun>(reader.GetString(0)),
                    new RunSearchCursor(query.Sort, createdAt.Ticks, reader.GetGuid(2), duration < 0 ? -1 : duration * 10)));
            }
        }

        var items = rows.Take(limit).Select(row => row.Run).ToArray();
        var next = rows.Count > limit ? rows[limit - 1].Position : null;

        RunCount? count = null;
        if (query.Count != RunCountMode.None)
        {
            var cap = query.Count == RunCountMode.Exact ? RunSearchQuery.ExactCountCap : RunSearchQuery.EstimateCap;
            var (countSql, countParameters) = PostgresRunSearch.Count(query, cap);
            await using var command = new NpgsqlCommand(countSql, connection);
            Bind(command, countParameters);
            var counted = Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken), System.Globalization.CultureInfo.InvariantCulture);
            count = new RunCount(counted, counted >= cap, query.Count == RunCountMode.Estimate);
        }

        return new RunSearchPage(items, next, count);
    }

    /// <inheritdoc />
    /// <remarks><c>Top</c> is clamped to 1..1000; agents and owners are read by two separate queries and each list reports whether it was truncated.</remarks>
    public async ValueTask<RunFilterChoices> GetFilterChoicesAsync(RunFilterChoicesQuery query, CancellationToken cancellationToken = default)
    {
        var top = Math.Clamp(query.Top, 1, 1000);
        await using var connection = await OpenConnectionAsync(cancellationToken);

        var agents = new List<RunAgentChoice>();
        var (agentSql, agentParameters) = PostgresRunSearch.Choices(query, agents: true, top);
        await using (var command = new NpgsqlCommand(agentSql, connection))
        {
            Bind(command, agentParameters);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                if (!Guid.TryParse(reader.GetString(0), out var agentId)) continue;
                agents.Add(new RunAgentChoice(agentId, reader.IsDBNull(1) ? null : reader.GetString(1), reader.GetInt64(2)));
            }
        }

        var owners = new List<RunOwnerChoice>();
        var (ownerSql, ownerParameters) = PostgresRunSearch.Choices(query, agents: false, top);
        await using (var command = new NpgsqlCommand(ownerSql, connection))
        {
            Bind(command, ownerParameters);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                if (!reader.IsDBNull(0)) owners.Add(new RunOwnerChoice(reader.GetString(0), reader.GetInt64(2)));
            }
        }

        return new RunFilterChoices(agents.Take(top).ToArray(), owners.Take(top).ToArray(), agents.Count > top, owners.Count > top);
    }

    /// <inheritdoc />
    /// <remarks>Returns an empty dictionary without querying when no parent id is given.</remarks>
    public async ValueTask<IReadOnlyDictionary<Guid, int>> CountChildRunsAsync(
        string tenantId, IReadOnlyCollection<AgentRunId> parentRunIds, CancellationToken cancellationToken = default)
    {
        var counts = new Dictionary<Guid, int>();
        if (parentRunIds.Count == 0) return counts;

        await using var connection = await OpenConnectionAsync(cancellationToken);
        var (sql, parameters) = PostgresRunSearch.ChildCounts(tenantId, parentRunIds);
        await using var command = new NpgsqlCommand(sql, connection);
        Bind(command, parameters);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            if (Guid.TryParse(reader.GetString(0), out var parent)) counts[parent] = (int)reader.GetInt64(1);
        }

        return counts;
    }

    private static void Bind(NpgsqlCommand command, IEnumerable<RunSqlParameter> parameters)
    {
        foreach (var parameter in parameters)
        {
            if (parameter.Type is { } type) command.Parameters.Add(new NpgsqlParameter(parameter.Name, type) { Value = parameter.Value });
            else command.Parameters.AddWithValue(parameter.Name, parameter.Value);
        }
    }

    /// <inheritdoc />
    /// <remarks>Newest first, then by id descending; <paramref name="userId"/> narrows to runs of that user when not <c>null</c>.</remarks>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="limit"/> is not greater than zero, or <paramref name="offset"/> is negative.</exception>
    public async ValueTask<IReadOnlyList<AgentRun>> ListByStateAsync(
        string tenantId,
        AgentRunState state,
        string? userId,
        int limit,
        int offset = 0,
        CancellationToken cancellationToken = default)
    {
        if (limit <= 0) throw new ArgumentOutOfRangeException(nameof(limit), "limit must be greater than zero.");
        if (offset < 0) throw new ArgumentOutOfRangeException(nameof(offset), "offset must not be negative.");

        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT data FROM lari_agent_runs WHERE tenant_id = @tenant AND state = @state AND (@user::text IS NULL OR data->>'UserId' = @user) ORDER BY created_at DESC, id DESC OFFSET @offset LIMIT @limit",
            connection);
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("state", state.ToString());
        command.Parameters.AddWithValue("user", NpgsqlTypes.NpgsqlDbType.Text, (object?)userId ?? DBNull.Value);
        command.Parameters.AddWithValue("offset", offset);
        command.Parameters.AddWithValue("limit", limit);
        var runs = new List<AgentRun>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) runs.Add(Deserialize<AgentRun>(reader.GetString(0)));
        return runs;
    }

    /// <inheritdoc />
    /// <remarks>Counts the runs in the <c>Created</c>, <c>Queued</c>, <c>Running</c>, <c>WaitingForApproval</c> and <c>WaitingForInput</c> states across all tenants; the pending approvals are the waiting runs whose tool call is not decided yet. Never returns <c>null</c>.</remarks>
    public async ValueTask<RunActivityCounts?> CountActivityAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT state, count(*), "
            + "count(*) FILTER (WHERE data->'ToolCallCheckpoint'->>'WaitingForApprovalCallId' IS NOT NULL AND data->'ToolCallCheckpoint'->>'ApprovalGranted' IS NULL) "
            + "FROM lari_agent_runs WHERE state = ANY(@states) GROUP BY state",
            connection);
        command.Parameters.AddWithValue(
            "states",
            new[] { nameof(AgentRunState.Created), nameof(AgentRunState.Queued), nameof(AgentRunState.Running), nameof(AgentRunState.WaitingForApproval), nameof(AgentRunState.WaitingForInput) });
        long created = 0, queued = 0, running = 0, waiting = 0, pending = 0, asking = 0;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var count = reader.GetInt64(1);
            switch (reader.GetString(0))
            {
                case nameof(AgentRunState.Created): created = count; break;
                case nameof(AgentRunState.Queued): queued = count; break;
                case nameof(AgentRunState.Running): running = count; break;
                case nameof(AgentRunState.WaitingForApproval): waiting = count; pending = reader.GetInt64(2); break;
                case nameof(AgentRunState.WaitingForInput): asking = count; break;
            }
        }

        return new RunActivityCounts(created, queued, running, waiting, pending) { WaitingForInput = asking };
    }

    /// <inheritdoc />
    public bool SupportsUserQuestions => true;

    /// <inheritdoc />
    /// <remarks>Locks the run row, so the first response wins across replicas.</remarks>
    public async ValueTask<bool> TryRecordUserQuestionResponseAsync(
        AgentRunId runId, string tenantId, string toolCallId, UserQuestionResponse response,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var run = await LockAsync(connection, transaction, runId, cancellationToken);
        if (run is null || run.TenantId != tenantId || run.State != AgentRunState.WaitingForInput) return false;
        if (run.ToolCallCheckpoint is not { UserQuestion: { Response: null } pending } checkpoint || pending.CallId != toolCallId) return false;

        await WriteAsync(connection, transaction,
            run with { ToolCallCheckpoint = checkpoint with { UserQuestion = pending with { Response = response } } }, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyDictionary<Guid, AgentRunUsage>?> SummarizeAgentUsageAsync(
        string tenantId, DateTimeOffset since, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT data->'AgentId'->>'Value', max(created_at), count(*) FILTER (WHERE created_at >= @since) "
            + "FROM lari_agent_runs WHERE tenant_id = @tenant GROUP BY 1",
            connection);
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("since", since.ToUniversalTime());
        var usage = new Dictionary<Guid, AgentRunUsage>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            if (!reader.IsDBNull(0) && Guid.TryParse(reader.GetString(0), out var agent))
            {
                usage[agent] = new AgentRunUsage(reader.GetFieldValue<DateTimeOffset>(1), (int)reader.GetInt64(2));
            }
        }

        return usage;
    }

    /// <inheritdoc />
    /// <remarks>Counts the runs of the tenant waiting for approval whose tool call has no decision yet.</remarks>
    public async ValueTask<int> CountPendingApprovalsAsync(string tenantId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        // The filter of the approvals inbox: waiting for approval, a call is waiting and it is not decided yet.
        await using var command = new NpgsqlCommand(
            "SELECT count(*) FROM lari_agent_runs WHERE tenant_id = @tenant AND state = @state "
            + "AND data->'ToolCallCheckpoint'->>'WaitingForApprovalCallId' IS NOT NULL "
            + "AND data->'ToolCallCheckpoint'->>'ApprovalGranted' IS NULL",
            connection);
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("state", AgentRunState.WaitingForApproval.ToString());
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken));
    }

    /// <inheritdoc />
    /// <remarks>A plain insert; an existing step id makes the database error propagate.</remarks>
    public async ValueTask AppendStepAsync(RunStep step, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand("INSERT INTO lari_run_steps (id, sequence, data) VALUES (@id, @seq, @data)", connection);
        command.Parameters.AddWithValue("id", step.Id);
        command.Parameters.AddWithValue("seq", step.Sequence);
        var data = JsonbParameter(Serialize(step));
        data.ParameterName = "data";
        command.Parameters.Add(data);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <inheritdoc />
    /// <remarks>Calls <see cref="TryCompleteAsync"/> and ignores its result.</remarks>
    public async ValueTask CompleteAsync(RunCompletion completion, CancellationToken cancellationToken = default)
        => await TryCompleteAsync(completion, cancellationToken);

    /// <inheritdoc />
    public ValueTask<bool> TryCompleteAsync(RunCompletion completion, CancellationToken cancellationToken = default)
    {
        if (!AgentRunTransitions.IsTerminal(completion.FinalState))
        {
            throw new InvalidOperationException(
                $"CompleteAsync requires a terminal state, but {completion.FinalState} was requested.");
        }

        return TransitionAsync(
            completion.RunId, completion.FinalState, expectedFrom: null,
            run => run with
            {
                State = completion.FinalState,
                ErrorMessage = completion.ErrorMessage,
                CompletedAt = completion.CompletedAt,
                FencingToken = RunFencing.Advance(run.FencingToken, completion.FencingToken)
            },
            cancellationToken,
            completion.FencingToken);
    }

    /// <inheritdoc />
    /// <remarks>Runs in a transaction that locks the run row. A transition that the state machine does not allow is refused unless the run is already in the requested state; a missing run does nothing.</remarks>
    /// <exception cref="InvalidOperationException">The transition is not allowed, or the run is not in <paramref name="expectedFrom"/>.</exception>
    public async ValueTask UpdateStateAsync(
        AgentRunId runId, AgentRunState state, CancellationToken cancellationToken = default, AgentRunState? expectedFrom = null)
        => await TransitionAsync(runId, state, expectedFrom, run => run with { State = state }, cancellationToken);

    /// <inheritdoc />
    /// <remarks>Locks the run row and replaces the three values; does nothing when the run does not exist.</remarks>
    public ValueTask SetExecutionConfigurationAsync(
        AgentRunId runId, AgentRunExecutionMode executionMode, string? resolvedChatClientName, string? resolvedModelId,
        CancellationToken cancellationToken = default)
        => MutateAsync(
            runId,
            run => run with { ExecutionMode = executionMode, ResolvedChatClientName = resolvedChatClientName, ResolvedModelId = resolvedModelId },
            cancellationToken);

    /// <inheritdoc />
    /// <remarks>Locks the run row and sets the brand; does nothing when the run does not exist.</remarks>
    public ValueTask SetBrandAsync(AgentRunId runId, string brandId, CancellationToken cancellationToken = default)
        => MutateAsync(runId, run => run with { BrandId = brandId }, cancellationToken);

    /// <inheritdoc />
    /// <remarks>Locks the run row and replaces the checkpoint; <c>HadApproval</c> becomes true when the checkpoint is an approval one and is never cleared. Does nothing when the run does not exist.</remarks>
    public ValueTask SetToolCallCheckpointAsync(AgentRunId runId, ToolCallCheckpoint? checkpoint, CancellationToken cancellationToken = default)
        => MutateAsync(
            runId,
            run => run with { ToolCallCheckpoint = checkpoint, HadApproval = run.HadApproval || RunLabels.IsApprovalCheckpoint(checkpoint) },
            cancellationToken);

    /// <inheritdoc />
    /// <remarks>Locks the run row, so the narrowing cannot interleave with another one.</remarks>
    public async ValueTask<bool> TryNarrowPermissionCeilingAsync(
        AgentRunId runId, string tenantId, IReadOnlyList<string> ceiling, CancellationToken cancellationToken = default)
    {
        await MutateAsync(
            runId,
            run => string.Equals(run.TenantId, tenantId, StringComparison.Ordinal)
                ? run with { PermissionCeiling = Lari.AI.Core.Identity.Domain.PermissionCeilings.Narrow(run.PermissionCeiling, ceiling) }
                : run,
            cancellationToken);
        return true;
    }

    /// <inheritdoc />
    /// <remarks>Locks the run row and sets the heartbeat time without fencing; does nothing when the run does not exist.</remarks>
    public ValueTask RecordHeartbeatAsync(AgentRunId runId, DateTimeOffset heartbeatAt, CancellationToken cancellationToken = default)
        => MutateAsync(runId, run => run with { LastHeartbeatAt = heartbeatAt }, cancellationToken);

    /// <inheritdoc />
    public async ValueTask<bool> TryRecordHeartbeatAsync(
        AgentRunId runId, DateTimeOffset heartbeatAt, long fencingToken, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var run = await LockAsync(connection, transaction, runId, cancellationToken);
        if (run is null) return true;

        // The row is locked (FOR UPDATE): the comparison and the write cannot interleave with another worker's.
        if (RunFencing.IsStale(run.FencingToken, fencingToken)) return false;
        await WriteAsync(
            connection, transaction,
            run with { LastHeartbeatAt = heartbeatAt, FencingToken = RunFencing.Advance(run.FencingToken, fencingToken) },
            cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    /// <inheritdoc />
    /// <remarks>Locks the run row and applies the decision only when the run belongs to the tenant, is waiting for approval, and the checkpoint waits for exactly this tool call with no decision yet; returns <c>false</c> otherwise.</remarks>
    public ValueTask<bool> TryDecideToolCallAsync(
        AgentRunId runId, string tenantId, string toolCallId, bool approved, string? reason = null,
        CancellationToken cancellationToken = default)
        => TryDecideAsync(
            runId, tenantId, toolCallId,
            checkpoint => checkpoint with { ApprovalGranted = approved, ApprovalReason = reason },
            cancellationToken);

    /// <inheritdoc />
    /// <remarks>The conditions of <see cref="TryDecideToolCallAsync"/>, writing the approver and the statements under the same row lock.</remarks>
    public ValueTask<bool> TryRecordToolCallDecisionAsync(
        AgentRunId runId, string tenantId, string toolCallId, ToolCallDecision decision,
        CancellationToken cancellationToken = default)
        => TryDecideAsync(
            runId, tenantId, toolCallId,
            checkpoint => checkpoint with
            {
                ApprovalGranted = decision.Approved,
                ApprovalReason = decision.Reason,
                ApprovalDecidedBy = decision.DecidedBy,
                ApprovalValues = decision.Values
            },
            cancellationToken);

    private async ValueTask<bool> TryDecideAsync(
        AgentRunId runId, string tenantId, string toolCallId, Func<ToolCallCheckpoint, ToolCallCheckpoint> decide,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var run = await LockAsync(connection, transaction, runId, cancellationToken);
        if (run is null || run.TenantId != tenantId || run.State != AgentRunState.WaitingForApproval) return false;
        var checkpoint = run.ToolCallCheckpoint;
        if (checkpoint is null || checkpoint.WaitingForApprovalCallId != toolCallId || checkpoint.ApprovalGranted is not null) return false;

        await WriteAsync(connection, transaction,
            run with { ToolCallCheckpoint = decide(checkpoint) }, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    /// <inheritdoc />
    /// <remarks>Runs of the state whose last heartbeat (or, without one, creation time) is before the cutoff, ordered by id; <paramref name="afterRunId"/> continues after that id.</remarks>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="limit"/> is not greater than zero.</exception>
    public async ValueTask<IReadOnlyList<AgentRun>> ListStaleByStateAsync(
        AgentRunState state, DateTimeOffset heartbeatBefore, AgentRunId? afterRunId, int limit,
        CancellationToken cancellationToken = default)
    {
        if (limit <= 0) throw new ArgumentOutOfRangeException(nameof(limit), limit, "limit must be greater than zero.");

        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            """
            SELECT data FROM lari_agent_runs
            WHERE state = @state
              AND (last_heartbeat_at < @before OR (last_heartbeat_at IS NULL AND created_at < @before))
              AND (@after::uuid IS NULL OR id > @after::uuid)
            ORDER BY id LIMIT @limit
            """,
            connection);
        command.Parameters.AddWithValue("state", state.ToString());
        command.Parameters.AddWithValue("before", heartbeatBefore.UtcDateTime);
        command.Parameters.AddWithValue("after", (object?)afterRunId?.Value ?? DBNull.Value);
        command.Parameters.AddWithValue("limit", limit);
        var runs = new List<AgentRun>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) runs.Add(Deserialize<AgentRun>(reader.GetString(0)));
        return runs;
    }

    private async ValueTask MutateAsync(AgentRunId runId, Func<AgentRun, AgentRun> change, CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var run = await LockAsync(connection, transaction, runId, cancellationToken);
        if (run is null) return;
        await WriteAsync(connection, transaction, change(run), cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    private async ValueTask<bool> TransitionAsync(
        AgentRunId runId, AgentRunState next, AgentRunState? expectedFrom, Func<AgentRun, AgentRun> change, CancellationToken cancellationToken,
        long fencingToken = RunFencing.Unfenced)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var run = await LockAsync(connection, transaction, runId, cancellationToken);
        if (run is null) return true;

        // The fence is judged first: a worker that was replaced is refused, whatever state the run is in.
        if (RunFencing.IsStale(run.FencingToken, fencingToken)) return false;

        var allowed = AgentRunTransitions.SourcesOf(next).Contains(run.State)
            && (expectedFrom is not { } expected || run.State == expected);
        if (allowed)
        {
            await WriteAsync(connection, transaction, change(run), cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return true;
        }

        if (expectedFrom is { } expectedState && run.State != expectedState)
        {
            throw new InvalidOperationException(
                $"Run {runId.Value} is in {run.State}, not in the expected {expectedState}; transition to {next} refused.");
        }

        if (run.State == next) return true;
        throw new InvalidOperationException($"Run {runId.Value} cannot transition from {run.State} to {next}.");
    }

    private static async Task<AgentRun?> LockAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, AgentRunId runId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SELECT data FROM lari_agent_runs WHERE id = @id FOR UPDATE", connection, transaction);
        command.Parameters.AddWithValue("id", runId.Value);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? Deserialize<AgentRun>(reader.GetString(0)) : null;
    }

    private static async Task WriteAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, AgentRun run, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "UPDATE lari_agent_runs SET tenant_id = @tenant, state = @state, created_at = @created, last_heartbeat_at = @beat, data = @data WHERE id = @id",
            connection, transaction);
        Bind(command, run);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static void Bind(NpgsqlCommand command, AgentRun run)
    {
        command.Parameters.AddWithValue("id", run.Id.Value);
        command.Parameters.AddWithValue("tenant", run.TenantId);
        command.Parameters.AddWithValue("state", run.State.ToString());
        command.Parameters.AddWithValue("created", run.CreatedAt.UtcDateTime);
        command.Parameters.AddWithValue("beat", (object?)run.LastHeartbeatAt?.UtcDateTime ?? DBNull.Value);
        var data = JsonbParameter(Serialize(run));
        data.ParameterName = "data";
        command.Parameters.Add(data);
    }

    /// <inheritdoc />
    /// <remarks>Removes the runs of the session and the delegated child runs whose parent is one of them.</remarks>
    public async ValueTask<int> DeleteBySessionAsync(string tenantId, string sessionId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "DELETE FROM lari_agent_runs WHERE tenant_id = @tenant AND (data->>'SessionId' = @session OR data->'ParentRunId'->>'Value' IN "
            + "(SELECT id::text FROM lari_agent_runs WHERE tenant_id = @tenant AND data->>'SessionId' = @session))",
            connection);
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("session", sessionId);
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async ValueTask<int> DeleteByRunsAsync(string tenantId, IReadOnlyCollection<AgentRunId> runIds, CancellationToken cancellationToken = default)
    {
        if (runIds.Count == 0) return 0;
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "DELETE FROM lari_agent_runs WHERE tenant_id = @tenant AND (id::text = ANY(@ids) OR data->'ParentRunId'->>'Value' = ANY(@ids))",
            connection);
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("ids", runIds.Select(id => id.Value.ToString()).ToArray());
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <inheritdoc />
    /// <remarks>Removes at most <paramref name="batchSize"/> terminal runs created before the cutoff, picked by id; <c>created_at</c> is the indexed age.</remarks>
    public async ValueTask<int> DeleteTerminalOlderThanAsync(DateTimeOffset cutoff, int batchSize, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "DELETE FROM lari_agent_runs WHERE id IN (SELECT id FROM lari_agent_runs WHERE created_at < @cutoff "
            + "AND COALESCE((data->>'CompletedAt')::timestamptz, created_at) < @cutoff AND state = ANY(@states) LIMIT @batch)",
            connection);
        command.Parameters.AddWithValue("cutoff", cutoff);
        command.Parameters.AddWithValue("states", new[]
        {
            AgentRunState.Completed.ToString(), AgentRunState.Failed.ToString(),
            AgentRunState.Cancelled.ToString(), AgentRunState.TimedOut.ToString(), AgentRunState.Capped.ToString()
        });
        command.Parameters.AddWithValue("batch", batchSize);
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async ValueTask<int> DeleteTerminalOlderThanAsync(string tenantId, DateTimeOffset cutoff, int batchSize, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "DELETE FROM lari_agent_runs WHERE id IN (SELECT id FROM lari_agent_runs WHERE tenant_id = @tenant AND created_at < @cutoff "
            + "AND COALESCE((data->>'CompletedAt')::timestamptz, created_at) < @cutoff AND state = ANY(@states) LIMIT @batch)",
            connection);
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("cutoff", cutoff);
        command.Parameters.AddWithValue("states", new[]
        {
            AgentRunState.Completed.ToString(), AgentRunState.Failed.ToString(),
            AgentRunState.Cancelled.ToString(), AgentRunState.TimedOut.ToString(), AgentRunState.Capped.ToString()
        });
        command.Parameters.AddWithValue("batch", batchSize);
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<ExpiredRun>?> ListTerminalOlderThanAsync(string? tenantId, DateTimeOffset cutoff, int batchSize, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT tenant_id, id FROM lari_agent_runs WHERE " + (tenantId is null ? "" : "tenant_id = @tenant AND ")
            + "created_at < @cutoff AND COALESCE((data->>'CompletedAt')::timestamptz, created_at) < @cutoff AND state = ANY(@states) LIMIT @batch",
            connection);
        if (tenantId is not null) command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("cutoff", cutoff);
        command.Parameters.AddWithValue("states", new[]
        {
            AgentRunState.Completed.ToString(), AgentRunState.Failed.ToString(),
            AgentRunState.Cancelled.ToString(), AgentRunState.TimedOut.ToString(), AgentRunState.Capped.ToString()
        });
        command.Parameters.AddWithValue("batch", batchSize);
        var expired = new List<ExpiredRun>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            expired.Add(new ExpiredRun(reader.GetString(0), new AgentRunId(reader.GetGuid(1))));
        }

        return expired;
    }

    /// <inheritdoc />
    public async ValueTask<int> DeleteTerminalByIdsAsync(string tenantId, IReadOnlyCollection<AgentRunId> runIds, CancellationToken cancellationToken = default)
    {
        if (runIds.Count == 0) return 0;
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "DELETE FROM lari_agent_runs WHERE tenant_id = @tenant AND id::text = ANY(@ids) AND state = ANY(@states)",
            connection);
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("ids", runIds.Select(id => id.Value.ToString()).ToArray());
        command.Parameters.AddWithValue("states", new[]
        {
            AgentRunState.Completed.ToString(), AgentRunState.Failed.ToString(),
            AgentRunState.Cancelled.ToString(), AgentRunState.TimedOut.ToString(), AgentRunState.Capped.ToString()
        });
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<AgentRunId>> ListRunIdsBySessionAsync(string tenantId, string sessionId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT id FROM lari_agent_runs WHERE tenant_id = @tenant AND (data->>'SessionId' = @session OR data->'ParentRunId'->>'Value' IN "
            + "(SELECT id::text FROM lari_agent_runs WHERE tenant_id = @tenant AND data->>'SessionId' = @session))",
            connection);
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("session", sessionId);
        var ids = new List<AgentRunId>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            ids.Add(new AgentRunId(reader.GetGuid(0)));
        }

        return ids;
    }
}
