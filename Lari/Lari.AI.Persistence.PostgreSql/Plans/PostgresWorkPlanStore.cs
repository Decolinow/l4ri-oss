using Lari.AI.Core.Plans.Domain;
using Lari.AI.Core.Plans.Ports;
using Lari.AI.Persistence.PostgreSql.Shared;
using Npgsql;

namespace Lari.AI.Persistence.PostgreSql.Plans;

/// <summary>
/// Durable <see cref="IWorkPlanStore"/> in <c>lari_work_plans</c> and <c>lari_work_plan_events</c>. The plan is a JSONB document under
/// the columns that are filtered on; an update is one <c>UPDATE ... WHERE version = @expected</c>. The lease and the event counter are
/// columns a plan update never writes. Times used to order and compare are UTC ticks, so they are exact. The actor of an event is kept
/// only in its column, so erasing a user leaves no copy in the document.
/// </summary>
public sealed class PostgresWorkPlanStore : PostgresStoreBase, IWorkPlanStore
{
    private const string CreateTableSql = """
        CREATE TABLE IF NOT EXISTS lari_work_plans (
            id TEXT PRIMARY KEY,
            tenant_id TEXT NOT NULL,
            owner_user_id TEXT NOT NULL,
            status INT NOT NULL,
            version BIGINT NOT NULL,
            created_ticks BIGINT NOT NULL,
            updated_ticks BIGINT NOT NULL,
            finished_ticks BIGINT NULL,
            needs_scheduling BOOLEAN NOT NULL,
            run_ids UUID[] NOT NULL,
            user_ids TEXT[] NOT NULL,
            lease_owner TEXT NULL,
            lease_expires_ticks BIGINT NOT NULL DEFAULT 0,
            event_sequence BIGINT NOT NULL DEFAULT 0,
            plan_json JSONB NOT NULL
        );
        CREATE INDEX IF NOT EXISTS ix_lari_plans_tenant_created ON lari_work_plans (tenant_id, created_ticks DESC, id COLLATE "C" DESC);
        CREATE INDEX IF NOT EXISTS ix_lari_plans_tenant_owner ON lari_work_plans (tenant_id, owner_user_id, created_ticks DESC);
        CREATE INDEX IF NOT EXISTS ix_lari_plans_tenant_status ON lari_work_plans (tenant_id, status, updated_ticks);
        CREATE INDEX IF NOT EXISTS ix_lari_plans_runnable ON lari_work_plans (updated_ticks) WHERE needs_scheduling;
        CREATE INDEX IF NOT EXISTS ix_lari_plans_finished ON lari_work_plans (tenant_id, finished_ticks) WHERE finished_ticks IS NOT NULL;
        CREATE INDEX IF NOT EXISTS ix_lari_plans_runs ON lari_work_plans USING GIN (run_ids);
        CREATE INDEX IF NOT EXISTS ix_lari_plans_users ON lari_work_plans USING GIN (user_ids);
        CREATE TABLE IF NOT EXISTS lari_work_plan_events (
            plan_id TEXT NOT NULL,
            sequence BIGINT NOT NULL,
            tenant_id TEXT NOT NULL,
            actor TEXT NULL,
            event_json JSONB NOT NULL,
            PRIMARY KEY (plan_id, sequence)
        );
        CREATE INDEX IF NOT EXISTS ix_lari_plan_events_actor ON lari_work_plan_events (tenant_id, actor) WHERE actor IS NOT NULL;
        """;

    /// <summary>Creates the store over the given data source; its tables and indexes are created on first use.</summary>
    public PostgresWorkPlanStore(NpgsqlDataSource dataSource) : base(dataSource, CreateTableSql) { }

    /// <inheritdoc />
    public async ValueTask<WorkPlan> CreateAsync(WorkPlan plan, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var stored = plan with { Version = 1, Tasks = [.. plan.Tasks] };
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(
            """
            INSERT INTO lari_work_plans (id, tenant_id, owner_user_id, status, version, created_ticks, updated_ticks, finished_ticks,
                needs_scheduling, run_ids, user_ids, plan_json)
            VALUES (@id, @tenant, @owner, @status, @version, @created, @updated, @finished, @needs, @runs, @users, @json)
            ON CONFLICT (id) DO NOTHING
            """,
            connection);
        AddPlanParameters(command, stored);
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1
            ? stored
            : throw new InvalidOperationException($"A plan {plan.Id} already exists.");
    }

    /// <inheritdoc />
    public async ValueTask<WorkPlan?> GetAsync(string tenantId, string planId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand("SELECT plan_json FROM lari_work_plans WHERE id = @id AND tenant_id = @tenant", connection);
        command.Parameters.AddWithValue("id", planId);
        command.Parameters.AddWithValue("tenant", tenantId);
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is string json ? Deserialize<WorkPlan>(json) : null;
    }

    private static string AddQuery(NpgsqlCommand command, WorkPlanQuery query)
    {
        var where = "tenant_id = @tenant";
        command.Parameters.AddWithValue("tenant", query.TenantId);
        if (query.OwnerUserId is not null)
        {
            where += " AND owner_user_id = @owner";
            command.Parameters.AddWithValue("owner", query.OwnerUserId);
        }

        if (query.Statuses is { Count: > 0 } statuses)
        {
            where += " AND status = ANY(@statuses)";
            command.Parameters.AddWithValue("statuses", statuses.Select(s => (int)s).ToArray());
        }

        return where;
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<WorkPlan>> ListAsync(WorkPlanQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand { Connection = connection };
        var where = AddQuery(command, query);
        command.CommandText = $"SELECT plan_json FROM lari_work_plans WHERE {where} ORDER BY created_ticks DESC, id COLLATE \"C\" DESC OFFSET @offset LIMIT @limit";
        command.Parameters.AddWithValue("offset", Math.Max(0, query.Offset));
        command.Parameters.AddWithValue("limit", query.EffectiveLimit);
        var plans = new List<WorkPlan>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            plans.Add(Deserialize<WorkPlan>(reader.GetString(0)));
        }

        return plans;
    }

    /// <inheritdoc />
    public async ValueTask<int> CountAsync(WorkPlanQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand { Connection = connection };
        var where = AddQuery(command, query);
        command.CommandText = $"SELECT count(*) FROM lari_work_plans WHERE {where}";
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false));
    }

    /// <inheritdoc />
    public async ValueTask<WorkPlan?> TryUpdateAsync(WorkPlan next, long expectedVersion, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(next);
        var stored = next with { Version = expectedVersion + 1, Tasks = [.. next.Tasks] };
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(
            """
            UPDATE lari_work_plans SET owner_user_id = @owner, status = @status, version = @version, created_ticks = @created,
                updated_ticks = @updated, finished_ticks = @finished, needs_scheduling = @needs, run_ids = @runs, user_ids = @users,
                plan_json = @json
            WHERE id = @id AND tenant_id = @tenant AND version = @expected
            """,
            connection);
        AddPlanParameters(command, stored);
        command.Parameters.AddWithValue("expected", expectedVersion);
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1 ? stored : null;
    }

    /// <inheritdoc />
    public async ValueTask<PlanTaskRun?> FindByRunAsync(string tenantId, Guid runId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(
            "SELECT plan_json FROM lari_work_plans WHERE tenant_id = @tenant AND run_ids @> @run LIMIT 1", connection);
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("run", new[] { runId });
        if (await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not string json) return null;
        var plan = Deserialize<WorkPlan>(json);
        var task = plan.Tasks.FirstOrDefault(t => t.Attempts.Any(a => a.RunIds.Contains(runId)));
        return task is null ? null : new PlanTaskRun(plan, task);
    }

    /// <inheritdoc />
    public async ValueTask<PlanEvent?> AppendEventAsync(PlanEvent planEvent, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(planEvent);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        long sequence;
        // The row lock held until commit makes appends of one plan one at a time, so sequences have no gaps and appear in order.
        await using (var counter = new NpgsqlCommand(
            "UPDATE lari_work_plans SET event_sequence = event_sequence + 1 WHERE id = @id AND tenant_id = @tenant RETURNING event_sequence",
            connection, transaction))
        {
            counter.Parameters.AddWithValue("id", planEvent.PlanId);
            counter.Parameters.AddWithValue("tenant", planEvent.TenantId);
            if (await counter.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not long next) return null;
            sequence = next;
        }

        var stored = planEvent with { Sequence = sequence };
        await using (var insert = new NpgsqlCommand(
            "INSERT INTO lari_work_plan_events (plan_id, sequence, tenant_id, actor, event_json) VALUES (@id, @sequence, @tenant, @actor, @json)",
            connection, transaction))
        {
            insert.Parameters.AddWithValue("id", stored.PlanId);
            insert.Parameters.AddWithValue("sequence", stored.Sequence);
            insert.Parameters.AddWithValue("tenant", stored.TenantId);
            insert.Parameters.AddWithValue("actor", (object?)stored.Actor ?? DBNull.Value);
            var json = JsonbParameter(Serialize(stored with { Actor = null }));
            json.ParameterName = "json";
            insert.Parameters.Add(json);
            await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return stored;
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<PlanEvent>> ListEventsAsync(
        string tenantId, string planId, long afterSequence = 0, int limit = PlanConstants.MaxEventPage, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(
            "SELECT event_json, actor FROM lari_work_plan_events WHERE plan_id = @id AND tenant_id = @tenant AND sequence > @after ORDER BY sequence LIMIT @limit",
            connection);
        command.Parameters.AddWithValue("id", planId);
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("after", afterSequence);
        command.Parameters.AddWithValue("limit", Math.Clamp(limit, 1, PlanConstants.MaxEventPage));
        var events = new List<PlanEvent>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            events.Add(Deserialize<PlanEvent>(reader.GetString(0)) with { Actor = reader.IsDBNull(1) ? null : reader.GetString(1) });
        }

        return events;
    }

    /// <inheritdoc />
    public async ValueTask<bool> TryAcquireLeaseAsync(string tenantId, string planId, string owner, TimeSpan lease, DateTimeOffset now, CancellationToken cancellationToken = default)
        => await ExecuteLeaseAsync(
            "UPDATE lari_work_plans SET lease_owner = @owner, lease_expires_ticks = @expires WHERE id = @id AND tenant_id = @tenant AND (lease_owner IS NULL OR lease_owner = @owner OR lease_expires_ticks <= @now)",
            tenantId, planId, owner, now + lease, now, cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async ValueTask<bool> RenewLeaseAsync(string tenantId, string planId, string owner, TimeSpan lease, DateTimeOffset now, CancellationToken cancellationToken = default)
        => await ExecuteLeaseAsync(
            "UPDATE lari_work_plans SET lease_expires_ticks = @expires WHERE id = @id AND tenant_id = @tenant AND lease_owner = @owner",
            tenantId, planId, owner, now + lease, now, cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async ValueTask ReleaseLeaseAsync(string tenantId, string planId, string owner, CancellationToken cancellationToken = default)
        => await ExecuteLeaseAsync(
            "UPDATE lari_work_plans SET lease_owner = NULL WHERE id = @id AND tenant_id = @tenant AND lease_owner = @owner",
            tenantId, planId, owner, default, default, cancellationToken).ConfigureAwait(false);

    private async ValueTask<bool> ExecuteLeaseAsync(
        string sql, string tenantId, string planId, string owner, DateTimeOffset expires, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("id", planId);
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("expires", expires.UtcTicks);
        command.Parameters.AddWithValue("now", now.UtcTicks);
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<WorkPlanRef>> ListRunnableAsync(DateTimeOffset now, int limit, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(
            "SELECT tenant_id, id FROM lari_work_plans WHERE needs_scheduling AND (lease_owner IS NULL OR lease_expires_ticks <= @now) ORDER BY updated_ticks, id COLLATE \"C\" LIMIT @limit",
            connection);
        command.Parameters.AddWithValue("now", now.UtcTicks);
        command.Parameters.AddWithValue("limit", Math.Max(1, limit));
        var refs = new List<WorkPlanRef>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            refs.Add(new WorkPlanRef(reader.GetString(0), reader.GetString(1)));
        }

        return refs;
    }

    /// <inheritdoc />
    public async ValueTask<int> DeleteFinishedBeforeAsync(string tenantId, DateTimeOffset cutoff, int limit, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        // One statement: a plan and its journal go together.
        await using var command = new NpgsqlCommand(
            """
            WITH doomed AS (
                SELECT id FROM lari_work_plans WHERE tenant_id = @tenant AND finished_ticks < @cutoff
                ORDER BY finished_ticks LIMIT @limit FOR UPDATE
            ), events AS (
                DELETE FROM lari_work_plan_events WHERE plan_id IN (SELECT id FROM doomed)
            ), plans AS (
                DELETE FROM lari_work_plans WHERE id IN (SELECT id FROM doomed) RETURNING 1
            )
            SELECT count(*) FROM plans
            """,
            connection);
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("cutoff", cutoff.UtcTicks);
        command.Parameters.AddWithValue("limit", Math.Max(1, limit));
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false));
    }

    /// <inheritdoc />
    public async ValueTask<int> AnonymizeUserAsync(string tenantId, string userId, string replacement, CancellationToken cancellationToken = default)
    {
        var ids = new List<string>();
        await using (var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false))
        {
            await using var command = new NpgsqlCommand(
                """
                SELECT id FROM lari_work_plans WHERE tenant_id = @tenant AND user_ids @> @users
                UNION
                SELECT plan_id FROM lari_work_plan_events WHERE tenant_id = @tenant AND actor = @user
                """,
                connection);
            command.Parameters.AddWithValue("tenant", tenantId);
            command.Parameters.AddWithValue("user", userId);
            command.Parameters.AddWithValue("users", new[] { userId });
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                ids.Add(reader.GetString(0));
            }
        }

        var changed = 0;
        foreach (var id in ids)
        {
            // Retried until it wins the compare-and-set, or the plan is gone.
            while (await GetAsync(tenantId, id, cancellationToken).ConfigureAwait(false) is { } plan)
            {
                if (await TryUpdateAsync(PlanUserData.Erase(plan, userId, replacement), plan.Version, cancellationToken).ConfigureAwait(false) is null)
                {
                    continue;
                }

                changed++;
                break;
            }

            // The events go last: an interrupted erasure still finds the plan when it is repeated.
            await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var command = new NpgsqlCommand(
                "UPDATE lari_work_plan_events SET actor = @replacement WHERE plan_id = @id AND tenant_id = @tenant AND actor = @user", connection);
            command.Parameters.AddWithValue("id", id);
            command.Parameters.AddWithValue("tenant", tenantId);
            command.Parameters.AddWithValue("user", userId);
            command.Parameters.AddWithValue("replacement", replacement);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        return changed;
    }

    private static void AddPlanParameters(NpgsqlCommand command, WorkPlan plan)
    {
        command.Parameters.AddWithValue("id", plan.Id);
        command.Parameters.AddWithValue("tenant", plan.TenantId);
        command.Parameters.AddWithValue("owner", plan.OwnerUserId);
        command.Parameters.AddWithValue("status", (int)plan.Status);
        command.Parameters.AddWithValue("version", plan.Version);
        command.Parameters.AddWithValue("created", plan.CreatedAt.UtcTicks);
        command.Parameters.AddWithValue("updated", plan.UpdatedAt.UtcTicks);
        command.Parameters.AddWithValue("finished", plan.IsTerminal && plan.FinishedAt is { } finished ? (object)finished.UtcTicks : DBNull.Value);
        command.Parameters.AddWithValue("needs", plan.NeedsScheduling);
        command.Parameters.AddWithValue("runs", plan.Tasks.SelectMany(t => t.Attempts).SelectMany(a => a.RunIds).Distinct().ToArray());
        command.Parameters.AddWithValue("users", PlanUserData.UserIds(plan).ToArray());
        var json = JsonbParameter(Serialize(plan));
        json.ParameterName = "json";
        command.Parameters.Add(json);
    }
}
