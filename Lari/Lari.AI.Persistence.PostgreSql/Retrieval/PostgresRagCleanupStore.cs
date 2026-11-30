using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Persistence.PostgreSql.Shared;
using Npgsql;
using NpgsqlTypes;

namespace Lari.AI.Persistence.PostgreSql.Retrieval;

/// <summary>
/// PostgreSQL <see cref="IRagCleanupStore"/> over <c>lari_rag_cleanup_tasks</c>. <c>attempts</c>, <c>last_error</c> and
/// <c>updated_at</c> are changed in place by <see cref="RecordFailureAsync"/>, so they are authoritative and overlaid on the
/// stored JSON when a task is read. A task id belongs to one tenant: enqueueing an id that exists under another tenant throws
/// <see cref="UnauthorizedAccessException"/>.
/// </summary>
public sealed class PostgresRagCleanupStore : PostgresStoreBase, IRagCleanupStore
{
    private const string CreateTableSql = """
        CREATE TABLE IF NOT EXISTS lari_rag_cleanup_tasks (
            task_id UUID PRIMARY KEY,
            tenant_id TEXT NOT NULL,
            created_at TIMESTAMPTZ NOT NULL,
            updated_at TIMESTAMPTZ NOT NULL,
            attempts INT NOT NULL DEFAULT 0,
            last_error TEXT NULL,
            data JSONB NOT NULL
        );
        CREATE INDEX IF NOT EXISTS ix_lari_rag_cleanup_tenant_created ON lari_rag_cleanup_tasks (tenant_id, created_at, task_id);
        """;

    /// <summary>Creates the store over the given data source; the <c>lari_rag_cleanup_tasks</c> table and its index are created is created on first use.</summary>
    /// <param name="dataSource">The Npgsql data source the store opens its connections from.</param>
    public PostgresRagCleanupStore(NpgsqlDataSource dataSource)
        : base(dataSource, CreateTableSql)
    {
    }

    /// <inheritdoc />
    /// <remarks>An <c>INSERT ... ON CONFLICT (task_id) DO UPDATE</c> that only applies when the stored row has the same tenant.</remarks>
    /// <exception cref="ArgumentNullException"><paramref name="task"/> is <c>null</c>.</exception>
    /// <exception cref="UnauthorizedAccessException">A task with the same id belongs to another tenant.</exception>
    public async ValueTask EnqueueAsync(RagCleanupTask task, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(task);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            """
            INSERT INTO lari_rag_cleanup_tasks (task_id, tenant_id, created_at, updated_at, attempts, last_error, data)
            VALUES (@id, @tenant, @created, @updated, @attempts, @error, @data)
            ON CONFLICT (task_id) DO UPDATE SET
                created_at = EXCLUDED.created_at, updated_at = EXCLUDED.updated_at, attempts = EXCLUDED.attempts,
                last_error = EXCLUDED.last_error, data = EXCLUDED.data
            WHERE lari_rag_cleanup_tasks.tenant_id = EXCLUDED.tenant_id
            """,
            connection);
        command.Parameters.AddWithValue("id", task.Id);
        command.Parameters.AddWithValue("tenant", task.TenantId);
        command.Parameters.Add(PostgresSql.Timestamp("created", task.CreatedAt));
        command.Parameters.Add(PostgresSql.Timestamp("updated", task.UpdatedAt));
        command.Parameters.AddWithValue("attempts", task.Attempts);
        command.Parameters.Add(PostgresSql.Param("error", NpgsqlDbType.Text, task.LastError));
        command.Parameters.Add(PostgresSql.Jsonb("data", Serialize(task)));
        if (await command.ExecuteNonQueryAsync(cancellationToken) == 0)
        {
            throw new UnauthorizedAccessException("The cleanup task belongs to another tenant and cannot be overwritten.");
        }
    }

    /// <inheritdoc />
    /// <remarks>Oldest first, then by id; returns an empty list without querying when <paramref name="limit"/> is zero or negative.</remarks>
    public async ValueTask<IReadOnlyList<RagCleanupTask>> ListAsync(
        string tenantId, int limit, CancellationToken cancellationToken = default)
    {
        if (limit <= 0)
        {
            return [];
        }

        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT data, attempts, last_error, updated_at FROM lari_rag_cleanup_tasks WHERE tenant_id = @tenant ORDER BY created_at, task_id LIMIT @limit",
            connection);
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("limit", limit);
        var result = new List<RagCleanupTask>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            result.Add(Deserialize<RagCleanupTask>(reader.GetString(0)) with
            {
                Attempts = reader.GetInt32(1),
                LastError = PostgresSql.ReadNullableString(reader, 2),
                UpdatedAt = PostgresSql.ReadTimestamp(reader, 3)
            });
        }

        return result;
    }

    /// <inheritdoc />
    public async ValueTask<bool> CompleteAsync(Guid id, string tenantId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "DELETE FROM lari_rag_cleanup_tasks WHERE task_id = @id AND tenant_id = @tenant", connection);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("tenant", tenantId);
        return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    /// <inheritdoc />
    /// <remarks>Increments the attempt counter and stores the error and the current UTC time; does nothing when the task does not exist.</remarks>
    public async ValueTask RecordFailureAsync(
        Guid id, string tenantId, string error, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            """
            UPDATE lari_rag_cleanup_tasks SET attempts = attempts + 1, last_error = @error, updated_at = @now
            WHERE task_id = @id AND tenant_id = @tenant
            """,
            connection);
        command.Parameters.Add(PostgresSql.Param("error", NpgsqlDbType.Text, error));
        command.Parameters.Add(PostgresSql.Timestamp("now", DateTimeOffset.UtcNow));
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("tenant", tenantId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
