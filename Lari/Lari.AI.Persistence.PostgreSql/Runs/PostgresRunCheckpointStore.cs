using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Persistence.PostgreSql.Shared;
using Npgsql;

namespace Lari.AI.Persistence.PostgreSql.Runs;

/// <summary>
/// Durable <see cref="IRunCheckpointStore"/>: one JSONB checkpoint per run, replaced on every upsert. It implements run
/// fencing (<see cref="RunFencing"/>): the upsert is one statement whose <c>ON CONFLICT ... DO UPDATE</c> has a
/// <c>WHERE</c> on the stored <c>FencingToken</c>, so the comparison and the write are atomic and a refused write affects
/// zero rows. A row without the property (written before fencing existed) reads as token 0.
/// </summary>
public sealed class PostgresRunCheckpointStore : PostgresStoreBase, IRunCheckpointStore
{
    private const string CreateTableSql = """
        CREATE TABLE IF NOT EXISTS lari_run_checkpoints (
            run_id UUID PRIMARY KEY,
            data JSONB NOT NULL
        );
        """;

    /// <summary>Creates the store over the given data source; the <c>lari_run_checkpoints</c> table is created is created on first use.</summary>
    /// <param name="dataSource">The Npgsql data source the store opens its connections from.</param>
    public PostgresRunCheckpointStore(NpgsqlDataSource dataSource) : base(dataSource, CreateTableSql) { }

    internal const string UpsertSql = """
        INSERT INTO lari_run_checkpoints (run_id, data) VALUES (@run, @data)
        ON CONFLICT (run_id) DO UPDATE
        SET data = EXCLUDED.data || jsonb_build_object(
            'FencingToken',
            GREATEST(COALESCE((lari_run_checkpoints.data->>'FencingToken')::bigint, 0), @token))
        WHERE @token = 0 OR COALESCE((lari_run_checkpoints.data->>'FencingToken')::bigint, 0) <= @token
        """;

    /// <inheritdoc />
    /// <remarks>Calls <see cref="TryUpsertAsync"/> and ignores its result, so a write refused by the fence is dropped silently.</remarks>
    public async ValueTask UpsertAsync(AgentRunCheckpoint checkpoint, CancellationToken cancellationToken = default)
        => await TryUpsertAsync(checkpoint, cancellationToken);

    /// <inheritdoc />
    public async ValueTask<bool> TryUpsertAsync(AgentRunCheckpoint checkpoint, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(UpsertSql, connection);
        command.Parameters.AddWithValue("run", checkpoint.RunId.Value);
        var data = JsonbParameter(Serialize(checkpoint));
        data.ParameterName = "data";
        command.Parameters.Add(data);
        command.Parameters.Add(new NpgsqlParameter("token", NpgsqlTypes.NpgsqlDbType.Bigint) { Value = checkpoint.FencingToken });
        return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    /// <inheritdoc />
    public async ValueTask<AgentRunCheckpoint?> GetAsync(AgentRunId runId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand("SELECT data FROM lari_run_checkpoints WHERE run_id = @run", connection);
        command.Parameters.AddWithValue("run", runId.Value);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? Deserialize<AgentRunCheckpoint>(reader.GetString(0)) : null;
    }

    /// <inheritdoc />
    public async ValueTask<AgentRunCheckpoint?> GetAsync(string tenantId, AgentRunId runId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(tenantId)) return null;
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT data FROM lari_run_checkpoints WHERE run_id = @run AND data->>'TenantId' = @tenant", connection);
        command.Parameters.AddWithValue("run", runId.Value);
        command.Parameters.AddWithValue("tenant", tenantId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? Deserialize<AgentRunCheckpoint>(reader.GetString(0)) : null;
    }

    /// <inheritdoc />
    public async ValueTask<int> DeleteByRunsAsync(IReadOnlyCollection<AgentRunId> runIds, CancellationToken cancellationToken = default)
    {
        if (runIds.Count == 0) return 0;
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand("DELETE FROM lari_run_checkpoints WHERE run_id = ANY(@runs)", connection);
        command.Parameters.AddWithValue("runs", runIds.Select(runId => runId.Value).ToArray());
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
