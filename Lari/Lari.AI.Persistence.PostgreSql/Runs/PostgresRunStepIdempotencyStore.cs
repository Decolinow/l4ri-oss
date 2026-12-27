using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Persistence.PostgreSql.Shared;
using Npgsql;

namespace Lari.AI.Persistence.PostgreSql.Runs;

/// <summary>
/// Durable <see cref="IRunStepIdempotencyStore"/>. The primary key makes <see cref="TryBeginAsync"/> a single atomic
/// insert, so two workers racing on the same step cannot both be told they began it. A step that was begun and never
/// completed is taken over by the same single statement once its begin lease has passed.
/// </summary>
public sealed class PostgresRunStepIdempotencyStore : PostgresStoreBase, IRunStepIdempotencyStore
{
    private const string CreateTableSql = """
        CREATE TABLE IF NOT EXISTS lari_run_step_idempotency (
            run_id UUID NOT NULL,
            step_type TEXT NOT NULL,
            step_key TEXT NOT NULL,
            created_at TIMESTAMPTZ NOT NULL,
            completed BOOLEAN NOT NULL DEFAULT FALSE,
            is_error BOOLEAN NOT NULL DEFAULT FALSE,
            response TEXT NOT NULL DEFAULT '',
            completed_at TIMESTAMPTZ NULL,
            PRIMARY KEY (run_id, step_type, step_key)
        );
        """;

    /// <summary>How long a begun, uncompleted step keeps its owner. Longer than the longest tool call.</summary>
    public static readonly TimeSpan DefaultBeginLease = TimeSpan.FromMinutes(5);

    private readonly TimeSpan _beginLease;

    /// <summary>Creates the store over the given data source; the <c>lari_run_step_idempotency</c> table is created on first use.</summary>
    /// <param name="dataSource">The Npgsql data source the store opens its connections from.</param>
    /// <param name="beginLease">How long a begun, uncompleted step keeps its owner; <see cref="DefaultBeginLease"/> when <c>null</c>.</param>
    public PostgresRunStepIdempotencyStore(NpgsqlDataSource dataSource, TimeSpan? beginLease = null)
        : base(dataSource, CreateTableSql)
    {
        _beginLease = beginLease ?? DefaultBeginLease;
    }

    /// <inheritdoc />
    /// <remarks>One <c>INSERT ... ON CONFLICT DO UPDATE</c>: it succeeds for a new step, or takes over a step that was begun, never completed and older than the begin lease. Returns <c>false</c> when the step is held or completed.</remarks>
    public async ValueTask<bool> TryBeginAsync(AgentRunId runId, string stepType, string stepKey, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "INSERT INTO lari_run_step_idempotency (run_id, step_type, step_key, created_at) VALUES (@run, @type, @key, @now) "
            + "ON CONFLICT (run_id, step_type, step_key) DO UPDATE SET created_at = @now "
            + "WHERE lari_run_step_idempotency.completed = FALSE AND lari_run_step_idempotency.created_at < @expired",
            connection);
        var now = DateTime.UtcNow;
        command.Parameters.AddWithValue("run", runId.Value);
        command.Parameters.AddWithValue("type", stepType);
        command.Parameters.AddWithValue("key", stepKey);
        command.Parameters.AddWithValue("now", now);
        command.Parameters.AddWithValue("expired", now - _beginLease);
        // One row is affected by the insert, or by the take-over of an expired begun step; none when the step is held.
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    /// <inheritdoc />
    /// <remarks>Marks the step completed with the response and the current UTC time; does nothing when the step was never begun.</remarks>
    public async ValueTask CompleteAsync(
        AgentRunId runId, string stepType, string stepKey, string response, bool isError, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "UPDATE lari_run_step_idempotency SET completed = TRUE, is_error = @error, response = @response, completed_at = @now "
            + "WHERE run_id = @run AND step_type = @type AND step_key = @key",
            connection);
        command.Parameters.AddWithValue("run", runId.Value);
        command.Parameters.AddWithValue("type", stepType);
        command.Parameters.AddWithValue("key", stepKey);
        command.Parameters.AddWithValue("error", isError);
        command.Parameters.AddWithValue("response", response);
        command.Parameters.AddWithValue("now", DateTime.UtcNow);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <inheritdoc />
    /// <remarks>Deletes the completed steps whose completion time is before the cutoff; steps that were never completed are kept.</remarks>
    public async ValueTask<int> RemoveExpiredAsync(DateTimeOffset completedBefore, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "DELETE FROM lari_run_step_idempotency WHERE completed = TRUE AND completed_at < @cutoff",
            connection);
        command.Parameters.AddWithValue("cutoff", completedBefore.UtcDateTime);
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async ValueTask<RunStepIdempotencyRecord?> GetAsync(AgentRunId runId, string stepType, string stepKey, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT created_at, completed, is_error, response, completed_at FROM lari_run_step_idempotency "
            + "WHERE run_id = @run AND step_type = @type AND step_key = @key",
            connection);
        command.Parameters.AddWithValue("run", runId.Value);
        command.Parameters.AddWithValue("type", stepType);
        command.Parameters.AddWithValue("key", stepKey);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        return new RunStepIdempotencyRecord(runId, stepType, stepKey, new DateTimeOffset(reader.GetDateTime(0), TimeSpan.Zero))
        {
            Completed = reader.GetBoolean(1),
            IsError = reader.GetBoolean(2),
            Response = reader.GetString(3),
            CompletedAt = reader.IsDBNull(4) ? null : new DateTimeOffset(reader.GetDateTime(4), TimeSpan.Zero)
        };
    }

    /// <inheritdoc />
    public async ValueTask<int> DeleteByRunsAsync(IReadOnlyCollection<AgentRunId> runIds, CancellationToken cancellationToken = default)
    {
        if (runIds.Count == 0) return 0;
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand("DELETE FROM lari_run_step_idempotency WHERE run_id = ANY(@runs)", connection);
        command.Parameters.AddWithValue("runs", runIds.Select(runId => runId.Value).ToArray());
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
