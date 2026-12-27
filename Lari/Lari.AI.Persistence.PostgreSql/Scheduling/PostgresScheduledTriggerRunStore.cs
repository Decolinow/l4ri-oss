using Lari.AI.Core.Scheduling.Ports;
using Lari.AI.Persistence.PostgreSql.Shared;
using Npgsql;
using NpgsqlTypes;

namespace Lari.AI.Persistence.PostgreSql.Scheduling;

/// <summary>
/// Durable <see cref="IScheduledTriggerRunStore"/> (table <c>lari_scheduled_trigger_runs</c>), shared by every replica. One row per
/// (trigger, tenant) holds the last run. <see cref="TryClaimAsync"/> is one <c>INSERT ... ON CONFLICT DO UPDATE ... WHERE</c>: the update
/// applies only when the last run is at least one interval old, so of the replicas whose passes fall in the same interval exactly one
/// gets a row back from <c>RETURNING</c>. Like the MongoDB store, a row of a trigger that stopped running is removed
/// <see cref="RetentionAfterInterval"/> after the interval of its last claim ended: a claim deletes the expired rows of every
/// trigger, at most once an hour in a process.
/// </summary>
public sealed class PostgresScheduledTriggerRunStore : PostgresStoreBase, IScheduledTriggerRunStore
{
    private const string CreateTableSql = """
        CREATE TABLE IF NOT EXISTS lari_scheduled_trigger_runs (
            trigger_name TEXT NOT NULL,
            tenant_id TEXT NOT NULL,
            started_at TIMESTAMPTZ NOT NULL,
            finished_at TIMESTAMPTZ NULL,
            outcome TEXT NOT NULL,
            error TEXT NULL,
            expires_at TIMESTAMPTZ NOT NULL,
            PRIMARY KEY (trigger_name, tenant_id)
        );
        CREATE INDEX IF NOT EXISTS ix_lari_scheduled_trigger_runs_expires ON lari_scheduled_trigger_runs (expires_at);
        """;

    /// <summary>How long a row outlives the interval of its last claim before it is removed.</summary>
    public static readonly TimeSpan RetentionAfterInterval = TimeSpan.FromDays(30);

    private static readonly TimeSpan PurgeEvery = TimeSpan.FromHours(1);

    // The time of the claim that last purged, as ticks of the claim's own clock; 0 before the first purge.
    private long _lastPurgeTicks;

    /// <summary>Creates the store over the given data source; the <c>lari_scheduled_trigger_runs</c> table is created on first use.</summary>
    /// <param name="dataSource">The Npgsql data source the store opens its connections from.</param>
    public PostgresScheduledTriggerRunStore(NpgsqlDataSource dataSource)
        : base(dataSource, CreateTableSql)
    {
    }

    /// <inheritdoc />
    public bool IsDurable => true;

    /// <inheritdoc />
    public async Task<ScheduledTriggerRunRecord?> GetAsync(string triggerName, string tenantId, CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT started_at, finished_at, outcome, error FROM lari_scheduled_trigger_runs WHERE trigger_name = @trigger AND tenant_id = @tenant",
            connection);
        command.Parameters.AddWithValue("trigger", triggerName);
        command.Parameters.AddWithValue("tenant", tenantId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? Read(triggerName, tenantId, reader, 0) : null;
    }

    /// <inheritdoc />
    /// <remarks>Atomic across replicas; a store error propagates and the dispatcher skips the pass.</remarks>
    public Task<bool> TryClaimAsync(
        string triggerName, string tenantId, DateTimeOffset startedAt, TimeSpan interval, CancellationToken cancellationToken)
        => ClaimAsync(triggerName, tenantId, startedAt, startedAt - interval, inclusive: true, startedAt + interval, cancellationToken);

    /// <inheritdoc />
    /// <remarks>Atomic across replicas, as <see cref="TryClaimAsync"/>.</remarks>
    public Task<bool> TryClaimSinceAsync(
        string triggerName, string tenantId, DateTimeOffset startedAt, DateTimeOffset notBefore, CancellationToken cancellationToken)
        => ClaimAsync(triggerName, tenantId, startedAt, notBefore, inclusive: false, startedAt + TimeSpan.FromDays(1), cancellationToken);

    private async Task<bool> ClaimAsync(
        string triggerName, string tenantId, DateTimeOffset startedAt, DateTimeOffset due, bool inclusive, DateTimeOffset keepUntil,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            """
            INSERT INTO lari_scheduled_trigger_runs (trigger_name, tenant_id, started_at, finished_at, outcome, error, expires_at)
            VALUES (@trigger, @tenant, @started, NULL, @running, NULL, @expires)
            ON CONFLICT (trigger_name, tenant_id) DO UPDATE
            SET started_at = EXCLUDED.started_at, finished_at = NULL, outcome = EXCLUDED.outcome, error = NULL,
                expires_at = EXCLUDED.expires_at
            WHERE lari_scheduled_trigger_runs.started_at < @due
                OR (@inclusive AND lari_scheduled_trigger_runs.started_at = @due)
            RETURNING 1
            """,
            connection);
        command.Parameters.AddWithValue("trigger", triggerName);
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.Add(PostgresSql.Timestamp("started", startedAt));
        command.Parameters.Add(PostgresSql.Timestamp("due", due));
        command.Parameters.AddWithValue("inclusive", inclusive);
        command.Parameters.Add(PostgresSql.Timestamp("expires", keepUntil + RetentionAfterInterval));
        command.Parameters.AddWithValue("running", ScheduledTriggerOutcome.Running.ToString());
        var claimed = await command.ExecuteScalarAsync(cancellationToken) is not null;
        await PurgeExpiredIfDueAsync(connection, startedAt, cancellationToken);
        return claimed;
    }

    /// <summary>Removes the rows whose expiry is before <paramref name="now"/> and returns how many were removed.</summary>
    /// <param name="now">The time to compare the expiry with.</param>
    /// <param name="cancellationToken">Cancels the statement.</param>
    public async Task<int> PurgeExpiredAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        return await DeleteExpiredAsync(connection, now, cancellationToken);
    }

    private async Task PurgeExpiredIfDueAsync(NpgsqlConnection connection, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var last = Interlocked.Read(ref _lastPurgeTicks);
        if (last != 0 && now.UtcTicks - last < PurgeEvery.Ticks)
        {
            return;
        }

        // One caller per window purges; the rest of a pass that raced it skips.
        if (Interlocked.CompareExchange(ref _lastPurgeTicks, now.UtcTicks, last) != last)
        {
            return;
        }

        try
        {
            await DeleteExpiredAsync(connection, now, cancellationToken);
        }
        catch
        {
            // The claim is already written; try the purge again on the next pass.
            Interlocked.Exchange(ref _lastPurgeTicks, last);
            throw;
        }
    }

    private static async Task<int> DeleteExpiredAsync(NpgsqlConnection connection, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("DELETE FROM lari_scheduled_trigger_runs WHERE expires_at < @now", connection);
        command.Parameters.Add(PostgresSql.Timestamp("now", now));
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async Task SaveAsync(ScheduledTriggerRunRecord record, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(record);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            """
            INSERT INTO lari_scheduled_trigger_runs (trigger_name, tenant_id, started_at, finished_at, outcome, error, expires_at)
            VALUES (@trigger, @tenant, @started, @finished, @outcome, @error, @expires)
            ON CONFLICT (trigger_name, tenant_id) DO UPDATE
            SET started_at = EXCLUDED.started_at, finished_at = EXCLUDED.finished_at, outcome = EXCLUDED.outcome, error = EXCLUDED.error
            """,
            connection);
        command.Parameters.AddWithValue("trigger", record.TriggerName);
        command.Parameters.AddWithValue("tenant", record.TenantId);
        command.Parameters.Add(PostgresSql.Timestamp("started", record.LastStartedAt));
        command.Parameters.Add(PostgresSql.Timestamp("finished", record.LastFinishedAt));
        command.Parameters.AddWithValue("outcome", record.LastOutcome.ToString());
        command.Parameters.Add(PostgresSql.Param("error", NpgsqlDbType.Text, record.LastError));
        // The expiry of a row that is only saved is set at insert; the claim of each interval moves it.
        command.Parameters.Add(PostgresSql.Timestamp("expires", record.LastStartedAt + RetentionAfterInterval));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<ScheduledTriggerRunRecord>> ListAsync(CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT started_at, finished_at, outcome, error, trigger_name, tenant_id FROM lari_scheduled_trigger_runs ORDER BY trigger_name, tenant_id",
            connection);
        var records = new List<ScheduledTriggerRunRecord>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            records.Add(Read(reader.GetString(4), reader.GetString(5), reader, 0));
        }

        return records;
    }

    private static ScheduledTriggerRunRecord Read(string triggerName, string tenantId, NpgsqlDataReader reader, int first)
        => new(
            triggerName,
            tenantId,
            PostgresSql.ReadTimestamp(reader, first),
            PostgresSql.ReadNullableTimestamp(reader, first + 1),
            Enum.TryParse<ScheduledTriggerOutcome>(reader.GetString(first + 2), out var outcome) ? outcome : ScheduledTriggerOutcome.Failed,
            PostgresSql.ReadNullableString(reader, first + 3));
}
