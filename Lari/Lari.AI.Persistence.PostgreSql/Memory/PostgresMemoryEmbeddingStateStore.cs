using Lari.AI.Core.Memory.Vector;
using Lari.AI.Persistence.PostgreSql.Shared;
using Npgsql;
using NpgsqlTypes;

namespace Lari.AI.Persistence.PostgreSql.Memory;

/// <summary>
/// PostgreSQL <see cref="IMemoryEmbeddingStateStore"/> over <c>lari_memory_embedding_states</c>: one row per tenant (the tenant id,
/// normalised with <c>Trim().ToLowerInvariant()</c>, is the primary key), the whole state as JSONB, and the run state, the run lease
/// and the time of last change on indexed columns. The columns are authoritative for those three fields. The first insert is one
/// <c>INSERT ... ON CONFLICT DO NOTHING</c>, a replace is one <c>UPDATE</c> guarded by the expected time of last change, and a claim
/// locks the due row with <c>FOR UPDATE SKIP LOCKED</c> inside a transaction, so two replicas never get the same run.
/// </summary>
public sealed class PostgresMemoryEmbeddingStateStore : PostgresStoreBase, IMemoryEmbeddingStateStore
{
    private const string CreateTableSql = """
        CREATE TABLE IF NOT EXISTS lari_memory_embedding_states (
            tenant_id TEXT NOT NULL PRIMARY KEY,
            run_state TEXT NULL,
            lease_until TIMESTAMPTZ NULL,
            updated_at TIMESTAMPTZ NOT NULL,
            data JSONB NOT NULL
        );
        CREATE INDEX IF NOT EXISTS ix_lari_mes_run ON lari_memory_embedding_states (run_state, lease_until);
        """;

    private const string ReadColumns = "data, run_state, lease_until, updated_at";

    /// <summary>Creates the store over the given data source; the <c>lari_memory_embedding_states</c> table and its index is created on first use.</summary>
    /// <param name="dataSource">The Npgsql data source the store opens its connections from.</param>
    public PostgresMemoryEmbeddingStateStore(NpgsqlDataSource dataSource)
        : base(dataSource, CreateTableSql)
    {
    }

    /// <inheritdoc />
    /// <remarks>The tenant id is trimmed and lower-cased before the lookup.</remarks>
    /// <exception cref="ArgumentException"><paramref name="tenantId"/> is null or blank.</exception>
    public async ValueTask<MemoryEmbeddingState?> GetAsync(string tenantId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            $"SELECT {ReadColumns} FROM lari_memory_embedding_states WHERE tenant_id = @tenant", connection);
        command.Parameters.AddWithValue("tenant", NormalizeTenant(tenantId));
        return (await ReadStatesAsync(command, cancellationToken)).FirstOrDefault();
    }

    /// <inheritdoc />
    /// <remarks>An <c>INSERT ... ON CONFLICT (tenant_id) DO UPDATE</c> with no version check.</remarks>
    /// <exception cref="ArgumentNullException"><paramref name="state"/> is <c>null</c>.</exception>
    /// <exception cref="ArgumentException">The tenant id of <paramref name="state"/> is null or blank.</exception>
    public async ValueTask UpsertAsync(MemoryEmbeddingState state, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentException.ThrowIfNullOrWhiteSpace(state.TenantId);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            """
            INSERT INTO lari_memory_embedding_states (tenant_id, run_state, lease_until, updated_at, data)
            VALUES (@tenant, @runState, @lease, @updated, @data)
            ON CONFLICT (tenant_id) DO UPDATE SET
                run_state = EXCLUDED.run_state, lease_until = EXCLUDED.lease_until,
                updated_at = EXCLUDED.updated_at, data = EXCLUDED.data
            """,
            connection);
        Bind(command, state);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <inheritdoc />
    /// <remarks>With no <paramref name="expectedUpdatedAt"/> it is an <c>INSERT ... ON CONFLICT DO NOTHING</c>; otherwise one <c>UPDATE</c> guarded by the stored time of last change. Returns <c>true</c> when exactly one row was written.</remarks>
    /// <exception cref="ArgumentNullException"><paramref name="state"/> is <c>null</c>.</exception>
    /// <exception cref="ArgumentException">The tenant id of <paramref name="state"/> is null or blank.</exception>
    public async ValueTask<bool> TryReplaceAsync(
        MemoryEmbeddingState state, DateTimeOffset? expectedUpdatedAt, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentException.ThrowIfNullOrWhiteSpace(state.TenantId);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            expectedUpdatedAt is null
                // The primary key makes the first insert atomic: of several callers that found no state, one row is written.
                ? """
                  INSERT INTO lari_memory_embedding_states (tenant_id, run_state, lease_until, updated_at, data)
                  VALUES (@tenant, @runState, @lease, @updated, @data)
                  ON CONFLICT (tenant_id) DO NOTHING
                  """
                : """
                  UPDATE lari_memory_embedding_states SET
                      run_state = @runState, lease_until = @lease, updated_at = @updated, data = @data
                  WHERE tenant_id = @tenant AND updated_at = @expected
                  """,
            connection);
        Bind(command, state);
        if (expectedUpdatedAt is not null)
        {
            command.Parameters.Add(PostgresSql.Timestamp("expected", expectedUpdatedAt));
        }

        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    /// <inheritdoc />
    /// <remarks>In one transaction, locks the oldest due row (run <c>Pending</c> or <c>Running</c> with no lease or an expired one) with <c>FOR UPDATE SKIP LOCKED</c>, moves a pending run to running, sets the lease and the time of last change, and returns the claimed state; <c>null</c> when nothing is due.</remarks>
    public async ValueTask<MemoryEmbeddingState?> ClaimRunAsync(
        DateTimeOffset now, DateTimeOffset leaseUntil, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        MemoryEmbeddingState? picked;
        await using (var select = new NpgsqlCommand(
            $"""
            SELECT {ReadColumns} FROM lari_memory_embedding_states
            WHERE run_state IN ('Pending','Running') AND (lease_until IS NULL OR lease_until < @now)
            ORDER BY updated_at, tenant_id
            LIMIT 1
            FOR UPDATE SKIP LOCKED
            """,
            connection,
            transaction))
        {
            select.Parameters.Add(PostgresSql.Timestamp("now", now));
            picked = (await ReadStatesAsync(select, cancellationToken)).FirstOrDefault();
        }

        if (picked?.Run is not { } run)
        {
            await transaction.RollbackAsync(cancellationToken);
            return null;
        }

        var claimed = picked with
        {
            Run = run with
            {
                State = run.State == MemoryReindexState.Pending ? MemoryReindexState.Running : run.State,
                LeaseUntil = leaseUntil
            },
            UpdatedAt = now
        };
        await using (var update = new NpgsqlCommand(
            """
            UPDATE lari_memory_embedding_states SET
                run_state = @runState, lease_until = @lease, updated_at = @updated, data = @data
            WHERE tenant_id = @tenant
            """,
            connection,
            transaction))
        {
            Bind(update, claimed);
            await update.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return claimed with { UpdatedAt = PostgresSql.ToMicroseconds(now) };
    }

    /// <inheritdoc />
    /// <remarks>Ordered by tenant id.</remarks>
    /// <exception cref="ArgumentNullException"><paramref name="states"/> is <c>null</c>.</exception>
    public async ValueTask<IReadOnlyList<MemoryEmbeddingState>> ListWithRunsAsync(
        IReadOnlyCollection<MemoryReindexState> states, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(states);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            $"SELECT {ReadColumns} FROM lari_memory_embedding_states WHERE run_state = ANY(@states) ORDER BY tenant_id", connection);
        command.Parameters.Add(PostgresSql.Param("states", NpgsqlDbType.Array | NpgsqlDbType.Text, states.Select(state => state.ToString()).ToArray()));
        return await ReadStatesAsync(command, cancellationToken);
    }

    /// <inheritdoc />
    /// <remarks>States whose <c>PendingPurges</c> list is not empty, ordered by tenant id.</remarks>
    public async ValueTask<IReadOnlyList<MemoryEmbeddingState>> ListWithPendingPurgesAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            $"""
            SELECT {ReadColumns} FROM lari_memory_embedding_states
            WHERE CASE WHEN jsonb_typeof(data->'PendingPurges') = 'array' THEN jsonb_array_length(data->'PendingPurges') ELSE 0 END > 0
            ORDER BY tenant_id
            """,
            connection);
        return await ReadStatesAsync(command, cancellationToken);
    }

    private static void Bind(NpgsqlCommand command, MemoryEmbeddingState state)
    {
        command.Parameters.AddWithValue("tenant", NormalizeTenant(state.TenantId));
        command.Parameters.Add(PostgresSql.Param("runState", NpgsqlDbType.Text, state.Run?.State.ToString()));
        command.Parameters.Add(PostgresSql.Timestamp("lease", state.Run?.LeaseUntil));
        command.Parameters.Add(PostgresSql.Timestamp("updated", state.UpdatedAt));
        command.Parameters.Add(PostgresSql.Jsonb("data", Serialize(state)));
    }

    private static async Task<IReadOnlyList<MemoryEmbeddingState>> ReadStatesAsync(NpgsqlCommand command, CancellationToken cancellationToken)
    {
        var states = new List<MemoryEmbeddingState>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var state = Deserialize<MemoryEmbeddingState>(reader.GetString(0));
            // The columns are authoritative for the run state, its lease and the time of last change.
            state = state with { UpdatedAt = PostgresSql.ReadTimestamp(reader, 3) };
            if (state.Run is { } run && !reader.IsDBNull(1))
            {
                state = state with
                {
                    Run = run with
                    {
                        State = Enum.Parse<MemoryReindexState>(reader.GetString(1)),
                        LeaseUntil = PostgresSql.ReadNullableTimestamp(reader, 2)
                    }
                };
            }

            states.Add(state);
        }

        return states;
    }

    private static string NormalizeTenant(string tenantId) => tenantId.Trim().ToLowerInvariant();
}
