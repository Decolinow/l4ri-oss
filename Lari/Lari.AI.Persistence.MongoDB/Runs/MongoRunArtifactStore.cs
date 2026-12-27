using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Persistence.MongoDB.Migrations;
using MongoDB.Driver;

namespace Lari.AI.Persistence.MongoDB.Runs;

/// <summary>
/// Durable <see cref="IRunArtifactStore"/>: only the metadata and access records of run artifacts. The file content stays in the
/// host's file store; this package never references a storage provider.
/// </summary>
public sealed class MongoRunArtifactStore : IRunArtifactStore, IMongoCollectionMigration
{
    private readonly IMongoCollection<RunArtifactRecord> _records;

    /// <summary>Binds the store to the <c>run_artifacts</c> collection of <paramref name="database"/>.</summary>
    /// <param name="database">The Mongo database that owns the collection.</param>
    public MongoRunArtifactStore(IMongoDatabase database)
    {
        _records = database.GetCollection<RunArtifactRecord>("run_artifacts");
    }

    /// <inheritdoc/>
    /// <remarks>Creates the unique index on (tenant, run, file id) and an index on <c>CreatedAt</c> used by retention.</remarks>
    public async Task MigrateAsync(CancellationToken cancellationToken)
    {
        await _records.Indexes.CreateOneAsync(
            new CreateIndexModel<RunArtifactRecord>(
                Builders<RunArtifactRecord>.IndexKeys
                    .Ascending(record => record.TenantId)
                    .Ascending(record => record.RunId)
                    .Ascending(record => record.FileId),
                new CreateIndexOptions { Unique = true }),
            cancellationToken: cancellationToken);
        // Retention deletes records by creation time.
        await _records.Indexes.CreateOneAsync(
            new CreateIndexModel<RunArtifactRecord>(Builders<RunArtifactRecord>.IndexKeys.Ascending(record => record.CreatedAt)),
            cancellationToken: cancellationToken);
    }

    /// <inheritdoc/>
    /// <remarks>Inserts each record in turn; a record that is already stored (duplicate key) is skipped, so a retry is harmless. The batch is not atomic.</remarks>
    public async ValueTask AddRangeAsync(IReadOnlyList<RunArtifactRecord> records, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(records);
        foreach (var record in records)
        {
            try
            {
                await _records.InsertOneAsync(record, null, cancellationToken);
            }
            catch (MongoWriteException ex) when (ex.WriteError?.Category == ServerErrorCategory.DuplicateKey)
            {
                // Already recorded: a retry is harmless.
            }
        }
    }

    /// <inheritdoc/>
    /// <remarks>Ordered by creation time, then workspace path.</remarks>
    public async ValueTask<IReadOnlyList<RunArtifactRecord>> ListByRunAsync(string tenantId, AgentRunId runId, CancellationToken cancellationToken = default)
        => await _records.Find(record => record.TenantId == tenantId && record.RunId == runId)
            .SortBy(record => record.CreatedAt).ThenBy(record => record.WorkspacePath)
            .ToListAsync(cancellationToken);

    /// <inheritdoc/>
    public async ValueTask<RunArtifactRecord?> GetAsync(string tenantId, AgentRunId runId, string fileId, CancellationToken cancellationToken = default)
        => await _records.Find(record => record.TenantId == tenantId && record.RunId == runId && record.FileId == fileId)
            .FirstOrDefaultAsync(cancellationToken);

    /// <inheritdoc/>
    /// <remarks>Deletes the records of every tenant created before the given instant and returns how many were removed.</remarks>
    public async ValueTask<int> RemoveCreatedBeforeAsync(DateTimeOffset createdBefore, CancellationToken cancellationToken = default)
    {
        var deleted = await _records.DeleteManyAsync(record => record.CreatedAt < createdBefore, cancellationToken);
        return (int)deleted.DeletedCount;
    }

    /// <inheritdoc/>
    /// <remarks>Removes the records only; the file bytes are in the host's file store.</remarks>
    public async ValueTask<int> DeleteByRunsAsync(string tenantId, IReadOnlyCollection<AgentRunId> runIds, CancellationToken cancellationToken = default)
    {
        if (runIds.Count == 0) return 0;
        var deleted = await _records.DeleteManyAsync(
            Builders<RunArtifactRecord>.Filter.And(
                Builders<RunArtifactRecord>.Filter.Eq(record => record.TenantId, tenantId),
                Builders<RunArtifactRecord>.Filter.In(record => record.RunId, runIds)),
            cancellationToken);
        return (int)Math.Min(deleted.DeletedCount, int.MaxValue);
    }
}
