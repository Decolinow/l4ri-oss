using System.Text.Json;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Persistence.PostgreSql.Shared;
using Npgsql;
using NpgsqlTypes;

namespace Lari.AI.Persistence.PostgreSql.Runs;

/// <summary>
/// Durable <see cref="IAgentRunEventStore"/>. The event is kept as a JSON blob (its <c>Data</c> is untyped and comes back as a
/// <see cref="JsonElement"/>, as on the Redis and MongoDB paths); the ids, sequence and timestamp are real columns so history
/// is queried without parsing every row. Appending is an upsert by the immutable event id, so a replayed feed is idempotent.
/// </summary>
public sealed class PostgresAgentRunEventStore : PostgresStoreBase, IAgentRunEventStore
{
    private const string CreateTableSql = """
        CREATE TABLE IF NOT EXISTS lari_agent_run_events (
            id UUID PRIMARY KEY,
            root_run_id UUID NOT NULL,
            run_id UUID NOT NULL,
            source_run_id UUID NULL,
            session_id TEXT NULL,
            tenant_id TEXT NOT NULL,
            sequence BIGINT NOT NULL,
            event_time TIMESTAMPTZ NOT NULL,
            event_json JSONB NOT NULL
        );
        CREATE INDEX IF NOT EXISTS ix_lari_run_events_root ON lari_agent_run_events (root_run_id, sequence);
        DROP INDEX IF EXISTS ix_lari_run_events_run;
        CREATE INDEX IF NOT EXISTS ix_lari_run_events_run_sequence ON lari_agent_run_events (run_id, sequence DESC);
        CREATE INDEX IF NOT EXISTS ix_lari_run_events_source ON lari_agent_run_events (source_run_id);
        CREATE INDEX IF NOT EXISTS ix_lari_run_events_session ON lari_agent_run_events (tenant_id, session_id, event_time);
        CREATE INDEX IF NOT EXISTS ix_lari_run_events_session_only ON lari_agent_run_events (session_id, event_time, sequence);
        """;

    /// <summary>Creates the store over the given data source; the <c>lari_agent_run_events</c> table and its indexes are created is created on first use.</summary>
    /// <param name="dataSource">The Npgsql data source the store opens its connections from.</param>
    public PostgresAgentRunEventStore(NpgsqlDataSource dataSource) : base(dataSource, CreateTableSql) { }

    /// <inheritdoc />
    /// <remarks>An <c>INSERT ... ON CONFLICT (id) DO UPDATE</c> by event id, so a replayed event overwrites the stored one. A missing root run id is stored as the run id.</remarks>
    public async ValueTask AppendAsync(AgentRunEvent runEvent, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            """
            INSERT INTO lari_agent_run_events (id, root_run_id, run_id, source_run_id, session_id, tenant_id, sequence, event_time, event_json)
            VALUES (@id, @root, @run, @source, @session, @tenant, @sequence, @time, @json)
            ON CONFLICT (id) DO UPDATE SET root_run_id = EXCLUDED.root_run_id, run_id = EXCLUDED.run_id, source_run_id = EXCLUDED.source_run_id,
                session_id = EXCLUDED.session_id, tenant_id = EXCLUDED.tenant_id, sequence = EXCLUDED.sequence,
                event_time = EXCLUDED.event_time, event_json = EXCLUDED.event_json
            """,
            connection);
        command.Parameters.AddWithValue("id", runEvent.EventId);
        command.Parameters.AddWithValue("root", (runEvent.RootRunId ?? runEvent.RunId).Value);
        command.Parameters.AddWithValue("run", runEvent.RunId.Value);
        command.Parameters.AddWithValue("source", (object?)runEvent.SourceRunId?.Value ?? DBNull.Value);
        command.Parameters.AddWithValue("session", (object?)runEvent.SessionId ?? DBNull.Value);
        command.Parameters.AddWithValue("tenant", runEvent.TenantId);
        command.Parameters.AddWithValue("sequence", runEvent.Sequence);
        command.Parameters.AddWithValue("time", runEvent.Timestamp.UtcDateTime);
        var json = JsonbParameter(JsonSerializer.Serialize(runEvent));
        json.ParameterName = "json";
        command.Parameters.Add(json);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <inheritdoc />
    /// <remarks>One <c>INSERT ... SELECT FROM unnest(...) ON CONFLICT (id) DO UPDATE</c> statement, so the batch is stored or not as a whole and a batch delivered again overwrites its rows. An id that is repeated in the batch keeps the later event.</remarks>
    public async ValueTask AppendBatchAsync(IReadOnlyList<AgentRunEvent> runEvents, CancellationToken cancellationToken = default)
    {
        if (runEvents.Count == 0)
        {
            return;
        }

        // A statement that updates one row twice is an error, so the later event of each id is the one written.
        var lastOfEachId = new Dictionary<Guid, AgentRunEvent>(runEvents.Count);
        foreach (var runEvent in runEvents)
        {
            lastOfEachId[runEvent.EventId] = runEvent;
        }

        var batch = lastOfEachId.Values.ToArray();
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            """
            INSERT INTO lari_agent_run_events (id, root_run_id, run_id, source_run_id, session_id, tenant_id, sequence, event_time, event_json)
            SELECT id, root_run_id, run_id, source_run_id, session_id, tenant_id, sequence, event_time, event_json::jsonb
            FROM unnest(@ids, @roots, @runs, @sources, @sessions, @tenants, @sequences, @times, @jsons)
                AS e(id, root_run_id, run_id, source_run_id, session_id, tenant_id, sequence, event_time, event_json)
            ON CONFLICT (id) DO UPDATE SET root_run_id = EXCLUDED.root_run_id, run_id = EXCLUDED.run_id, source_run_id = EXCLUDED.source_run_id,
                session_id = EXCLUDED.session_id, tenant_id = EXCLUDED.tenant_id, sequence = EXCLUDED.sequence,
                event_time = EXCLUDED.event_time, event_json = EXCLUDED.event_json
            """,
            connection);
        command.Parameters.Add(new NpgsqlParameter("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = batch.Select(e => e.EventId).ToArray() });
        command.Parameters.Add(new NpgsqlParameter("roots", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = batch.Select(e => (e.RootRunId ?? e.RunId).Value).ToArray() });
        command.Parameters.Add(new NpgsqlParameter("runs", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = batch.Select(e => e.RunId.Value).ToArray() });
        command.Parameters.Add(new NpgsqlParameter("sources", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = batch.Select(e => e.SourceRunId?.Value).ToArray() });
        command.Parameters.Add(new NpgsqlParameter("sessions", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = batch.Select(e => e.SessionId).ToArray() });
        command.Parameters.Add(new NpgsqlParameter("tenants", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = batch.Select(e => e.TenantId).ToArray() });
        command.Parameters.Add(new NpgsqlParameter("sequences", NpgsqlDbType.Array | NpgsqlDbType.Bigint) { Value = batch.Select(e => e.Sequence).ToArray() });
        command.Parameters.Add(new NpgsqlParameter("times", NpgsqlDbType.Array | NpgsqlDbType.TimestampTz) { Value = batch.Select(e => e.Timestamp.UtcDateTime).ToArray() });
        command.Parameters.Add(new NpgsqlParameter("jsons", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = batch.Select(e => JsonSerializer.Serialize(e)).ToArray() });
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <inheritdoc />
    /// <remarks>The highest stored sequence of events with this run id; 0 when there is none.</remarks>
    public async ValueTask<long> GetLastSequenceAsync(AgentRunId runId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand("SELECT max(sequence) FROM lari_agent_run_events WHERE run_id = @run", connection);
        command.Parameters.AddWithValue("run", runId.Value);
        return await command.ExecuteScalarAsync(cancellationToken) is long last ? last : 0;
    }

    /// <inheritdoc />
    /// <remarks>The id is first resolved to the root run id of any event that has it as root, run or source run. Only the root-scoped copies (events whose run id is the root) after <paramref name="afterSequence"/> are returned, ordered by sequence.</remarks>
    public async ValueTask<IReadOnlyList<AgentRunEvent>> GetByRunAsync(
        AgentRunId rootRunId, long afterSequence = 0, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);

        // The id may be a nested delegated run's own id: resolve it to its true root first.
        var effectiveRoot = rootRunId.Value;
        await using (var resolve = new NpgsqlCommand(
            "SELECT root_run_id FROM lari_agent_run_events WHERE root_run_id = @id OR run_id = @id OR source_run_id = @id LIMIT 1", connection))
        {
            resolve.Parameters.AddWithValue("id", rootRunId.Value);
            if (await resolve.ExecuteScalarAsync(cancellationToken) is Guid resolved) effectiveRoot = resolved;
        }

        // Only the root-scoped copies: what a client on the root run's live stream would have received.
        await using var command = new NpgsqlCommand(
            "SELECT event_json FROM lari_agent_run_events WHERE root_run_id = @root AND run_id = @root AND sequence > @after ORDER BY sequence",
            connection);
        command.Parameters.AddWithValue("root", effectiveRoot);
        command.Parameters.AddWithValue("after", afterSequence);
        return await ReadEventsAsync(command, cancellationToken);
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<AgentRunEvent>> GetByRunAsync(
        string tenantId, AgentRunId rootRunId, long afterSequence, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(tenantId)) return [];
        await using var connection = await OpenConnectionAsync(cancellationToken);
        var effectiveRoot = rootRunId.Value;
        await using (var resolve = new NpgsqlCommand(
            "SELECT root_run_id FROM lari_agent_run_events WHERE tenant_id = @tenant AND (root_run_id = @id OR run_id = @id OR source_run_id = @id) LIMIT 1", connection))
        {
            resolve.Parameters.AddWithValue("tenant", tenantId);
            resolve.Parameters.AddWithValue("id", rootRunId.Value);
            if (await resolve.ExecuteScalarAsync(cancellationToken) is Guid resolved) effectiveRoot = resolved;
        }

        await using var command = new NpgsqlCommand(
            "SELECT event_json FROM lari_agent_run_events WHERE tenant_id = @tenant AND root_run_id = @root AND run_id = @root AND sequence > @after ORDER BY sequence",
            connection);
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("root", effectiveRoot);
        command.Parameters.AddWithValue("after", afterSequence);
        return await ReadEventsAsync(command, cancellationToken);
    }

    /// <inheritdoc />
    /// <remarks>Root-scoped events of the session ordered by time and sequence, at most <paramref name="limit"/> rows (the value is passed to the database as given).</remarks>
    public async ValueTask<IReadOnlyList<AgentRunEvent>> GetBySessionAsync(
        string sessionId, int limit = 5_000, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT event_json FROM lari_agent_run_events WHERE session_id = @session AND run_id = root_run_id "
            + "ORDER BY event_time, sequence LIMIT @limit",
            connection);
        command.Parameters.AddWithValue("session", sessionId);
        command.Parameters.AddWithValue("limit", limit);
        return await ReadEventsAsync(command, cancellationToken);
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<AgentRunEvent>> GetBySessionNewestAsync(
        string sessionId, int limit, CancellationToken cancellationToken = default)
    {
        if (limit <= 0) return [];
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT event_json FROM (SELECT event_json, event_time, sequence FROM lari_agent_run_events WHERE session_id = @session AND run_id = root_run_id "
            + "ORDER BY event_time DESC, sequence DESC LIMIT @limit) newest ORDER BY event_time, sequence",
            connection);
        command.Parameters.AddWithValue("session", sessionId);
        command.Parameters.AddWithValue("limit", limit);
        return await ReadEventsAsync(command, cancellationToken);
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<AgentRunEvent>> GetBySessionAsync(
        string tenantId, string sessionId, int limit, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT event_json FROM lari_agent_run_events WHERE tenant_id = @tenant AND session_id = @session AND run_id = root_run_id "
            + "ORDER BY event_time, sequence LIMIT @limit",
            connection);
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("session", sessionId);
        command.Parameters.AddWithValue("limit", limit);
        return await ReadEventsAsync(command, cancellationToken);
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<AgentRunEvent>> GetBySessionNewestAsync(
        string tenantId, string sessionId, int limit, CancellationToken cancellationToken = default)
    {
        if (limit <= 0) return [];
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT event_json FROM (SELECT event_json, event_time, sequence FROM lari_agent_run_events WHERE tenant_id = @tenant AND session_id = @session AND run_id = root_run_id "
            + "ORDER BY event_time DESC, sequence DESC LIMIT @limit) newest ORDER BY event_time, sequence",
            connection);
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("session", sessionId);
        command.Parameters.AddWithValue("limit", limit);
        return await ReadEventsAsync(command, cancellationToken);
    }

    private static async Task<IReadOnlyList<AgentRunEvent>> ReadEventsAsync(NpgsqlCommand command, CancellationToken cancellationToken)
    {
        var events = new List<AgentRunEvent>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            if (JsonSerializer.Deserialize<AgentRunEvent>(reader.GetString(0)) is { } evt) events.Add(evt);
        }
        return events;
    }

    /// <inheritdoc />
    public async ValueTask<int> DeleteByRunsAsync(string tenantId, IReadOnlyCollection<AgentRunId> runIds, CancellationToken cancellationToken = default)
    {
        if (runIds.Count == 0) return 0;
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "DELETE FROM lari_agent_run_events WHERE tenant_id = @tenant AND (root_run_id = ANY(@ids) OR run_id = ANY(@ids))", connection);
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("ids", runIds.Select(id => id.Value).ToArray());
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <inheritdoc />
    /// <remarks>Removes the events filed under the session and the native events of the delegated child runs whose root run is one of the session's root runs.</remarks>
    public async ValueTask<int> DeleteBySessionAsync(string tenantId, string sessionId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "DELETE FROM lari_agent_run_events WHERE tenant_id = @tenant AND (session_id = @session OR root_run_id IN "
            + "(SELECT root_run_id FROM lari_agent_run_events WHERE tenant_id = @tenant AND session_id = @session))",
            connection);
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("session", sessionId);
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <inheritdoc />
    /// <remarks>Removes at most <paramref name="batchSize"/> events whose time is before the cutoff, picked by id.</remarks>
    public async ValueTask<int> DeleteOlderThanAsync(DateTimeOffset cutoff, int batchSize, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "DELETE FROM lari_agent_run_events WHERE id IN (SELECT id FROM lari_agent_run_events WHERE event_time < @cutoff LIMIT @batch)",
            connection);
        command.Parameters.AddWithValue("cutoff", cutoff);
        command.Parameters.AddWithValue("batch", batchSize);
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async ValueTask<int> DeleteOlderThanAsync(string tenantId, DateTimeOffset cutoff, int batchSize, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "DELETE FROM lari_agent_run_events WHERE id IN (SELECT id FROM lari_agent_run_events WHERE tenant_id = @tenant AND event_time < @cutoff LIMIT @batch)",
            connection);
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("cutoff", cutoff);
        command.Parameters.AddWithValue("batch", batchSize);
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
