using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Persistence.MongoDB.Migrations;
using MongoDB.Bson;
using MongoDB.Driver;

namespace Lari.AI.Persistence.MongoDB.Runs;

/// <summary>
/// MongoDB <see cref="IRunCheckpointStore"/> with run fencing (<see cref="RunFencing"/>). Every upsert is one
/// <c>findOneAndUpdate</c> with an update pipeline that keeps the stored document when it holds a higher
/// <see cref="AgentRunCheckpoint.FencingToken"/> than the write and replaces it otherwise, so the comparison and the write
/// are a single atomic document operation. Documents written before fencing existed have no token and read as 0.
/// </summary>
public sealed class MongoRunCheckpointStore : IRunCheckpointStore, IMongoCollectionMigration
{
    private readonly IMongoCollection<AgentRunCheckpoint> _checkpoints;

    /// <summary>Binds the store to the <c>run_checkpoints</c> collection of <paramref name="database"/>.</summary>
    /// <param name="database">The Mongo database that owns the collection.</param>
    public MongoRunCheckpointStore(IMongoDatabase database)
    {
        _checkpoints = database.GetCollection<AgentRunCheckpoint>("run_checkpoints");
    }

    /// <inheritdoc/>
    /// <remarks>Creates a non-unique index on <c>RunId</c>.</remarks>
    public async Task MigrateAsync(CancellationToken cancellationToken)
    {
        var indexKeys = Builders<AgentRunCheckpoint>.IndexKeys.Ascending(c => c.RunId);
        await _checkpoints.Indexes.CreateOneAsync(
            new CreateIndexModel<AgentRunCheckpoint>(indexKeys),
            cancellationToken: cancellationToken);
    }

    /// <inheritdoc/>
    /// <remarks>Same as <see cref="TryUpsertAsync"/>, ignoring whether the write was accepted.</remarks>
    public async ValueTask UpsertAsync(AgentRunCheckpoint checkpoint, CancellationToken cancellationToken = default)
        => await TryUpsertAsync(checkpoint, cancellationToken);

    /// <inheritdoc />
    public async ValueTask<bool> TryUpsertAsync(AgentRunCheckpoint checkpoint, CancellationToken cancellationToken = default)
    {
        var stored = await _checkpoints.FindOneAndUpdateAsync(
            Builders<AgentRunCheckpoint>.Filter.Eq(c => c.RunId, checkpoint.RunId),
            BuildFencedUpsert(checkpoint),
            new FindOneAndUpdateOptions<AgentRunCheckpoint> { IsUpsert = true, ReturnDocument = ReturnDocument.After },
            cancellationToken);

        // The pipeline keeps the stored document when its token is higher: the stored token then exceeds the write's.
        return stored is null || !RunFencing.IsStale(stored.FencingToken, checkpoint.FencingToken);
    }

    /// <inheritdoc/>
    public async ValueTask<AgentRunCheckpoint?> GetAsync(AgentRunId runId, CancellationToken cancellationToken = default)
        => await _checkpoints.Find(c => c.RunId == runId).FirstOrDefaultAsync(cancellationToken);

    /// <inheritdoc/>
    public async ValueTask<AgentRunCheckpoint?> GetAsync(string tenantId, AgentRunId runId, CancellationToken cancellationToken = default)
        => string.IsNullOrEmpty(tenantId) ? null : await _checkpoints.Find(c => c.RunId == runId && c.TenantId == tenantId).FirstOrDefaultAsync(cancellationToken);

    /// <summary>
    /// The update pipeline of a fenced upsert, as a single <c>$replaceWith</c> stage:
    /// <code>
    /// $cond: [ write is unfenced or stored token (0 when absent) &lt;= write token,
    ///          merge({_id}, literal fields of the checkpoint, FencingToken = max(stored, write)),
    ///          $$ROOT ]
    /// </code>
    /// Field values go through <c>$literal</c> so a message that starts with <c>$</c> is data, not an expression. Internal so
    /// the offline tests can render it.
    /// </summary>
    internal static UpdateDefinition<AgentRunCheckpoint> BuildFencedUpsert(AgentRunCheckpoint checkpoint)
    {
        var token = checkpoint.FencingToken;
        var fields = new BsonDocument();
        foreach (var element in checkpoint.ToBsonDocument())
        {
            if (element.Name is "FencingToken" or "_id")
            {
                continue;
            }

            fields[element.Name] = new BsonDocument("$literal", element.Value);
        }

        var storedToken = new BsonDocument("$ifNull", new BsonArray { "$FencingToken", 0L });
        fields["FencingToken"] = new BsonDocument("$max", new BsonArray { storedToken, token });

        var stage = new BsonDocument("$replaceWith", new BsonDocument("$cond", new BsonDocument
        {
            {
                "if", new BsonDocument("$or", new BsonArray
                {
                    new BsonDocument("$eq", new BsonArray { token, 0L }),
                    new BsonDocument("$lte", new BsonArray { storedToken, token })
                })
            },
            { "then", new BsonDocument("$mergeObjects", new BsonArray { new BsonDocument("_id", "$_id"), fields }) },
            { "else", "$$ROOT" }
        }));

        return Builders<AgentRunCheckpoint>.Update.Pipeline(
            new BsonDocumentStagePipelineDefinition<AgentRunCheckpoint, AgentRunCheckpoint>(new[] { stage }));
    }

    /// <inheritdoc />
    public async ValueTask<int> DeleteByRunsAsync(IReadOnlyCollection<AgentRunId> runIds, CancellationToken cancellationToken = default)
    {
        if (runIds.Count == 0) return 0;
        var deleted = await _checkpoints.DeleteManyAsync(
            Builders<AgentRunCheckpoint>.Filter.In(c => c.RunId, runIds), cancellationToken);
        return (int)Math.Min(deleted.DeletedCount, int.MaxValue);
    }
}
