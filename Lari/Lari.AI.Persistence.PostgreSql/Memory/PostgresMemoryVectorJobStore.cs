using Lari.AI.Core.Memory.Vector;
using Lari.AI.Persistence.PostgreSql.Shared;
using Npgsql;
using NpgsqlTypes;

namespace Lari.AI.Persistence.PostgreSql.Memory;

/// <summary>
/// PostgreSQL <see cref="IMemoryVectorJobStore"/> over <c>lari_memory_vector_jobs</c>: the state, schedule, lease, tenant, user, memory,
/// generation and kind on indexed columns, the whole job as JSONB. A claim is one <c>UPDATE ... RETURNING</c> over rows locked with
/// <c>FOR UPDATE SKIP LOCKED</c>, ranked per tenant so one backlog cannot starve another; replicas never take the same job, and an
/// expired lease is claimed again. The rows hold ids, counts and error codes, never memory text.
/// </summary>
public sealed class PostgresMemoryVectorJobStore : PostgresStoreBase, IMemoryVectorJobStore
{
    private const string CreateTableSql = """
        CREATE TABLE IF NOT EXISTS lari_memory_vector_jobs (
            tenant_id TEXT NOT NULL,
            job_id TEXT NOT NULL,
            user_id TEXT NOT NULL,
            memory_id TEXT NOT NULL,
            generation INTEGER NOT NULL,
            kind TEXT NOT NULL,
            state TEXT NOT NULL,
            next_attempt_at TIMESTAMPTZ NOT NULL,
            lease_until TIMESTAMPTZ NULL,
            created_at TIMESTAMPTZ NOT NULL,
            updated_at TIMESTAMPTZ NOT NULL,
            data JSONB NOT NULL,
            PRIMARY KEY (tenant_id, job_id)
        );
        CREATE INDEX IF NOT EXISTS ix_lari_mvj_due ON lari_memory_vector_jobs (state, next_attempt_at);
        CREATE INDEX IF NOT EXISTS ix_lari_mvj_memory ON lari_memory_vector_jobs (tenant_id, memory_id);
        CREATE INDEX IF NOT EXISTS ix_lari_mvj_user ON lari_memory_vector_jobs (tenant_id, user_id, updated_at DESC);
        CREATE INDEX IF NOT EXISTS ix_lari_mvj_generation ON lari_memory_vector_jobs (tenant_id, generation, state);
        CREATE INDEX IF NOT EXISTS ix_lari_mvj_purge ON lari_memory_vector_jobs (state, updated_at);
        """;

    private const string RetryableStates = "('Failed','Dead')";

    /// <summary>Creates the store over the given data source; the <c>lari_memory_vector_jobs</c> table and its indexes is created on first use.</summary>
    /// <param name="dataSource">The Npgsql data source the store opens its connections from.</param>
    public PostgresMemoryVectorJobStore(NpgsqlDataSource dataSource)
        : base(dataSource, CreateTableSql)
    {
    }

    /// <inheritdoc />
    /// <remarks>An upsert on <c>(tenant_id, job_id)</c> that only replaces a stored job in the <c>Failed</c> or <c>Dead</c> state; a job in another state is left unchanged.</remarks>
    public async ValueTask EnqueueAsync(MemoryVectorJob job, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            $"""
            INSERT INTO lari_memory_vector_jobs (tenant_id, job_id, user_id, memory_id, generation, kind, state, next_attempt_at, lease_until, created_at, updated_at, data)
            VALUES (@tenant, @job, @user, @memory, @generation, @kind, @state, @next, @lease, @created, @updated, @data)
            ON CONFLICT (tenant_id, job_id) DO UPDATE SET
                user_id = EXCLUDED.user_id, memory_id = EXCLUDED.memory_id, generation = EXCLUDED.generation, kind = EXCLUDED.kind,
                state = EXCLUDED.state, next_attempt_at = EXCLUDED.next_attempt_at, lease_until = EXCLUDED.lease_until,
                created_at = EXCLUDED.created_at, updated_at = EXCLUDED.updated_at, data = EXCLUDED.data
            WHERE lari_memory_vector_jobs.state IN {RetryableStates}
            """,
            connection);
        Bind(command, job);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <inheritdoc />
    /// <remarks>Claims <c>Pending</c> and <c>Failed</c> jobs that are due and <c>Running</c> jobs whose lease expired, at most <paramref name="limit"/> (raised to at least 1) and spread over tenants by rank; sets them to <c>Running</c> with the new lease.</remarks>
    public async ValueTask<IReadOnlyList<MemoryVectorJob>> ClaimDueAsync(
        DateTimeOffset now, DateTimeOffset leaseUntil, int limit, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            """
            WITH ranked AS (
                SELECT tenant_id, job_id, next_attempt_at,
                       row_number() OVER (PARTITION BY tenant_id ORDER BY next_attempt_at, job_id) AS rn
                FROM lari_memory_vector_jobs
                WHERE (state IN ('Pending','Failed') AND next_attempt_at <= @now)
                   OR (state = 'Running' AND lease_until < @now)
            ), picked AS (
                SELECT j.tenant_id, j.job_id, r.rn, r.next_attempt_at AS ord
                FROM lari_memory_vector_jobs j
                JOIN (SELECT tenant_id, job_id, rn, next_attempt_at FROM ranked ORDER BY rn, next_attempt_at LIMIT @limit) r
                  ON r.tenant_id = j.tenant_id AND r.job_id = j.job_id
                WHERE (j.state IN ('Pending','Failed') AND j.next_attempt_at <= @now)
                   OR (j.state = 'Running' AND j.lease_until < @now)
                FOR UPDATE OF j SKIP LOCKED
            ), claimed AS (
                UPDATE lari_memory_vector_jobs t
                SET state = 'Running', lease_until = @lease, updated_at = @now
                FROM picked
                WHERE t.tenant_id = picked.tenant_id AND t.job_id = picked.job_id
                RETURNING t.data, t.state, t.next_attempt_at, t.lease_until, t.updated_at, picked.rn, picked.ord
            )
            -- RETURNING has no order of its own: the round-robin rank of the claim is the order of the answer.
            SELECT data, state, next_attempt_at, lease_until, updated_at FROM claimed ORDER BY rn, ord
            """,
            connection);
        command.Parameters.Add(PostgresSql.Timestamp("now", now));
        command.Parameters.Add(PostgresSql.Timestamp("lease", leaseUntil));
        command.Parameters.AddWithValue("limit", Math.Max(1, limit));
        return await ReadJobsAsync(command, cancellationToken);
    }

    /// <inheritdoc />
    /// <remarks>Stores the job with its lease cleared; does nothing when the job does not exist.</remarks>
    public async ValueTask UpdateAsync(MemoryVectorJob job, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            """
            UPDATE lari_memory_vector_jobs SET
                state = @state, next_attempt_at = @next, lease_until = NULL, updated_at = @updated, data = @data
            WHERE tenant_id = @tenant AND job_id = @job
            """,
            connection);
        Bind(command, job with { LeaseUntil = null });
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async ValueTask<MemoryVectorJob?> GetAsync(string tenantId, string jobId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT data, state, next_attempt_at, lease_until, updated_at FROM lari_memory_vector_jobs WHERE tenant_id = @tenant AND job_id = @job", connection);
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("job", jobId);
        return (await ReadJobsAsync(command, cancellationToken)).FirstOrDefault();
    }

    /// <inheritdoc />
    /// <remarks>Most recently updated first, then by job id; a null or empty <paramref name="states"/> does not filter, and a negative <paramref name="limit"/> or <paramref name="offset"/> counts as 0.</remarks>
    public async ValueTask<IReadOnlyList<MemoryVectorJob>> ListAsync(
        string tenantId, string? userId, IReadOnlyCollection<MemoryVectorJobState>? states, int? generation, int limit, int offset,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            """
            SELECT data, state, next_attempt_at, lease_until, updated_at FROM lari_memory_vector_jobs
            WHERE tenant_id = @tenant AND (@user::text IS NULL OR user_id = @user)
              AND (@generation::integer IS NULL OR generation = @generation)
              AND (@states::text[] IS NULL OR state = ANY(@states))
            ORDER BY updated_at DESC, job_id
            LIMIT @limit OFFSET @offset
            """,
            connection);
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.Add(PostgresSql.Param("user", NpgsqlDbType.Text, userId));
        command.Parameters.Add(PostgresSql.Param("generation", NpgsqlDbType.Integer, generation));
        command.Parameters.Add(PostgresSql.Param(
            "states", NpgsqlDbType.Array | NpgsqlDbType.Text, states is { Count: > 0 } ? states.Select(state => state.ToString()).ToArray() : null));
        command.Parameters.AddWithValue("limit", Math.Max(0, limit));
        command.Parameters.AddWithValue("offset", Math.Max(0, offset));
        return await ReadJobsAsync(command, cancellationToken);
    }

    /// <inheritdoc />
    /// <remarks>Counted per state by the database.</remarks>
    public async ValueTask<MemoryVectorJobCounts> CountAsync(
        string tenantId, string? userId, int? generation, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            """
            SELECT state, count(*) FROM lari_memory_vector_jobs
            WHERE tenant_id = @tenant AND (@user::text IS NULL OR user_id = @user)
              AND (@generation::integer IS NULL OR generation = @generation)
            GROUP BY state
            """,
            connection);
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.Add(PostgresSql.Param("user", NpgsqlDbType.Text, userId));
        command.Parameters.Add(PostgresSql.Param("generation", NpgsqlDbType.Integer, generation));
        var counts = new Dictionary<MemoryVectorJobState, int>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            counts[Enum.Parse<MemoryVectorJobState>(reader.GetString(0))] = (int)reader.GetInt64(1);
        }

        return new MemoryVectorJobCounts(counts);
    }

    /// <inheritdoc />
    /// <remarks>In one transaction, locks up to <paramref name="limit"/> <c>Failed</c> or <c>Dead</c> jobs of the tenant (oldest update first, optionally only the given ids) with <c>FOR UPDATE SKIP LOCKED</c> and resets them to <c>Pending</c> with no attempts, no error and a next attempt of <paramref name="now"/>. Returns the number reset.</remarks>
    public async ValueTask<int> RequeueAsync(
        string tenantId, IReadOnlyCollection<string>? jobIds, int limit, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        List<MemoryVectorJob> picked;
        await using (var select = new NpgsqlCommand(
            $"""
            SELECT data, state, next_attempt_at, lease_until, updated_at FROM lari_memory_vector_jobs
            WHERE tenant_id = @tenant AND state IN {RetryableStates}
              AND (@jobs::text[] IS NULL OR job_id = ANY(@jobs))
            ORDER BY updated_at, job_id
            LIMIT @limit
            FOR UPDATE SKIP LOCKED
            """,
            connection,
            transaction))
        {
            select.Parameters.AddWithValue("tenant", tenantId);
            select.Parameters.Add(PostgresSql.Param("jobs", NpgsqlDbType.Array | NpgsqlDbType.Text, jobIds?.ToArray()));
            select.Parameters.AddWithValue("limit", Math.Max(0, limit));
            picked = (await ReadJobsAsync(select, cancellationToken)).ToList();
        }

        foreach (var job in picked)
        {
            var reset = job with
            {
                State = MemoryVectorJobState.Pending,
                Attempts = 0,
                NextAttemptAt = now,
                UpdatedAt = now,
                ErrorCode = null,
                LeaseUntil = null
            };
            await using var update = new NpgsqlCommand(
                """
                UPDATE lari_memory_vector_jobs SET
                    state = @state, next_attempt_at = @next, lease_until = NULL, updated_at = @updated, data = @data
                WHERE tenant_id = @tenant AND job_id = @job
                """,
                connection,
                transaction);
            Bind(update, reset);
            await update.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return picked.Count;
    }

    /// <inheritdoc />
    public async ValueTask<int> DeleteForMemoryAsync(string tenantId, string memoryId, CancellationToken cancellationToken = default)
        => await ExecuteAsync(
            "DELETE FROM lari_memory_vector_jobs WHERE tenant_id = @a AND memory_id = @b",
            NpgsqlDbType.Text, tenantId, memoryId, cancellationToken);

    /// <inheritdoc />
    public async ValueTask<int> DeleteForUserAsync(string tenantId, string userId, CancellationToken cancellationToken = default)
        => await ExecuteAsync(
            "DELETE FROM lari_memory_vector_jobs WHERE tenant_id = @a AND user_id = @b",
            NpgsqlDbType.Text, tenantId, userId, cancellationToken);

    /// <inheritdoc />
    public async ValueTask<int> DeleteForGenerationAsync(string tenantId, int generation, CancellationToken cancellationToken = default)
        => await ExecuteAsync(
            "DELETE FROM lari_memory_vector_jobs WHERE tenant_id = @a AND generation = @b",
            NpgsqlDbType.Integer, tenantId, generation, cancellationToken);

    /// <inheritdoc />
    /// <remarks>Deletes the jobs in the given states last updated before <paramref name="olderThan"/>, in every tenant.</remarks>
    /// <exception cref="ArgumentNullException"><paramref name="states"/> is <c>null</c>.</exception>
    public async ValueTask<int> PurgeAsync(
        IReadOnlyCollection<MemoryVectorJobState> states, DateTimeOffset olderThan, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "DELETE FROM lari_memory_vector_jobs WHERE state = ANY(@states) AND updated_at < @cutoff", connection);
        command.Parameters.Add(PostgresSql.Param("states", NpgsqlDbType.Array | NpgsqlDbType.Text, states.Select(state => state.ToString()).ToArray()));
        command.Parameters.Add(PostgresSql.Timestamp("cutoff", olderThan));
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <inheritdoc />
    /// <remarks>Counts the <c>Pending</c> jobs of every tenant and returns the oldest creation time among them.</remarks>
    public async ValueTask<(int Pending, DateTimeOffset? OldestPending)> GetQueueStatsAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT count(*), min(created_at) FROM lari_memory_vector_jobs WHERE state = 'Pending'", connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return ((int)reader.GetInt64(0), PostgresSql.ReadNullableTimestamp(reader, 1));
    }

    private async ValueTask<int> ExecuteAsync(string sql, NpgsqlDbType secondType, string tenantId, object second, CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("a", tenantId);
        command.Parameters.Add(PostgresSql.Param("b", secondType, second));
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static void Bind(NpgsqlCommand command, MemoryVectorJob job)
    {
        command.Parameters.AddWithValue("tenant", job.TenantId);
        command.Parameters.AddWithValue("job", job.Id);
        command.Parameters.AddWithValue("user", job.UserId);
        command.Parameters.AddWithValue("memory", job.MemoryId);
        command.Parameters.Add(PostgresSql.Param("generation", NpgsqlDbType.Integer, job.Generation));
        command.Parameters.AddWithValue("kind", job.Kind.ToString());
        command.Parameters.AddWithValue("state", job.State.ToString());
        command.Parameters.Add(PostgresSql.Timestamp("next", job.NextAttemptAt));
        command.Parameters.Add(PostgresSql.Timestamp("lease", job.LeaseUntil));
        command.Parameters.Add(PostgresSql.Timestamp("created", job.CreatedAt));
        command.Parameters.Add(PostgresSql.Timestamp("updated", job.UpdatedAt));
        command.Parameters.Add(PostgresSql.Jsonb("data", Serialize(job)));
    }

    private static async Task<IReadOnlyList<MemoryVectorJob>> ReadJobsAsync(NpgsqlCommand command, CancellationToken cancellationToken)
    {
        var jobs = new List<MemoryVectorJob>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var job = Deserialize<MemoryVectorJob>(reader.GetString(0));
            if (reader.FieldCount > 1)
            {
                // The columns are authoritative for the fields a claim or a requeue changes.
                job = job with
                {
                    State = Enum.Parse<MemoryVectorJobState>(reader.GetString(1)),
                    NextAttemptAt = PostgresSql.ReadTimestamp(reader, 2),
                    LeaseUntil = PostgresSql.ReadNullableTimestamp(reader, 3),
                    UpdatedAt = PostgresSql.ReadTimestamp(reader, 4)
                };
            }

            jobs.Add(job);
        }

        return jobs;
    }
}
