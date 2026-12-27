using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Persistence.PostgreSql.Shared;
using Npgsql;

namespace Lari.AI.Persistence.PostgreSql.Runs;

/// <summary>
/// Durable <see cref="IRunArtifactStore"/>: only the metadata and access records of run artifacts. The file content stays in the
/// host's file store; this package never references a storage provider. The primary key makes a repeated record harmless.
/// </summary>
public sealed class PostgresRunArtifactStore : PostgresStoreBase, IRunArtifactStore
{
    private const string CreateTableSql = """
        CREATE TABLE IF NOT EXISTS lari_run_artifacts (
            tenant_id TEXT NOT NULL,
            run_id UUID NOT NULL,
            file_id TEXT NOT NULL,
            name TEXT NOT NULL,
            workspace_path TEXT NOT NULL,
            bytes BIGINT NOT NULL,
            sha256 TEXT NOT NULL,
            owner_user_id TEXT NOT NULL,
            session_id TEXT NULL,
            created_at TIMESTAMPTZ NOT NULL,
            PRIMARY KEY (tenant_id, run_id, file_id)
        );
        CREATE INDEX IF NOT EXISTS ix_lari_run_artifacts_created_at ON lari_run_artifacts (created_at);
        """;

    private const string Columns = "file_id, name, workspace_path, bytes, sha256, owner_user_id, session_id, created_at";

    /// <summary>Creates the store over the given data source; the <c>lari_run_artifacts</c> table and its index are created is created on first use.</summary>
    /// <param name="dataSource">The Npgsql data source the store opens its connections from.</param>
    public PostgresRunArtifactStore(NpgsqlDataSource dataSource) : base(dataSource, CreateTableSql)
    {
    }

    /// <inheritdoc />
    /// <remarks>Inserts the records one by one with <c>ON CONFLICT DO NOTHING</c> on <c>(tenant_id, run_id, file_id)</c>, so a repeated record is ignored. The batch runs in one transaction: either every record is stored or, when one fails, none is. Does nothing when the list is empty.</remarks>
    /// <exception cref="ArgumentNullException"><paramref name="records"/> is <c>null</c>.</exception>
    public async ValueTask AddRangeAsync(IReadOnlyList<RunArtifactRecord> records, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(records);
        if (records.Count == 0) return;
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        foreach (var record in records)
        {
            await using var command = new NpgsqlCommand(
                "INSERT INTO lari_run_artifacts (tenant_id, run_id, " + Columns + ") "
                + "VALUES (@tenant, @run, @file, @name, @path, @bytes, @sha, @owner, @session, @created) "
                + "ON CONFLICT (tenant_id, run_id, file_id) DO NOTHING",
                connection, transaction);
            command.Parameters.AddWithValue("tenant", record.TenantId);
            command.Parameters.AddWithValue("run", record.RunId.Value);
            command.Parameters.AddWithValue("file", record.FileId);
            command.Parameters.AddWithValue("name", record.Name);
            command.Parameters.AddWithValue("path", record.WorkspacePath);
            command.Parameters.AddWithValue("bytes", record.Bytes);
            command.Parameters.AddWithValue("sha", record.Sha256);
            command.Parameters.AddWithValue("owner", record.OwnerUserId);
            command.Parameters.AddWithValue("session", (object?)record.SessionId ?? DBNull.Value);
            command.Parameters.AddWithValue("created", record.CreatedAt.UtcDateTime);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    /// <inheritdoc />
    /// <remarks>Ordered by creation time, then by workspace path with the <c>C</c> collation.</remarks>
    public async ValueTask<IReadOnlyList<RunArtifactRecord>> ListByRunAsync(string tenantId, AgentRunId runId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT " + Columns + " FROM lari_run_artifacts WHERE tenant_id = @tenant AND run_id = @run ORDER BY created_at, workspace_path COLLATE \"C\"",
            connection);
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("run", runId.Value);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var list = new List<RunArtifactRecord>();
        while (await reader.ReadAsync(cancellationToken)) list.Add(Read(reader, tenantId, runId));
        return list;
    }

    /// <inheritdoc />
    public async ValueTask<RunArtifactRecord?> GetAsync(string tenantId, AgentRunId runId, string fileId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT " + Columns + " FROM lari_run_artifacts WHERE tenant_id = @tenant AND run_id = @run AND file_id = @file",
            connection);
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("run", runId.Value);
        command.Parameters.AddWithValue("file", fileId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? Read(reader, tenantId, runId) : null;
    }

    /// <inheritdoc />
    /// <remarks>Deletes the records of every tenant created before the cutoff.</remarks>
    public async ValueTask<int> RemoveCreatedBeforeAsync(DateTimeOffset createdBefore, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand("DELETE FROM lari_run_artifacts WHERE created_at < @cutoff", connection);
        command.Parameters.AddWithValue("cutoff", createdBefore.UtcDateTime);
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static RunArtifactRecord Read(NpgsqlDataReader reader, string tenantId, AgentRunId runId) => new(
        tenantId, runId, reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetInt64(3), reader.GetString(4),
        reader.GetString(5), reader.IsDBNull(6) ? null : reader.GetString(6), new DateTimeOffset(reader.GetDateTime(7), TimeSpan.Zero));

    /// <inheritdoc />
    /// <remarks>Removes the records only; the file bytes are in the host's file store.</remarks>
    public async ValueTask<int> DeleteByRunsAsync(string tenantId, IReadOnlyCollection<AgentRunId> runIds, CancellationToken cancellationToken = default)
    {
        if (runIds.Count == 0) return 0;
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "DELETE FROM lari_run_artifacts WHERE tenant_id = @tenant AND run_id = ANY(@runs)", connection);
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("runs", runIds.Select(runId => runId.Value).ToArray());
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
