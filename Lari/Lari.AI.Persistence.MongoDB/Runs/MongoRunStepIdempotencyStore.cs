using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Persistence.MongoDB.Migrations;
using MongoDB.Driver;

namespace Lari.AI.Persistence.MongoDB.Runs;

/// <summary>
/// MongoDB-backed <see cref="IRunStepIdempotencyStore"/> over <c>run_step_idempotency</c>: one row per (run, step type, step key), inserted
/// when a step begins and completed with its response. The unique index arbitrates concurrent begins; a begun step that never completed
/// can be taken over once its begin lease has passed.
/// </summary>
public sealed class MongoRunStepIdempotencyStore : IRunStepIdempotencyStore, IMongoCollectionMigration
{
    /// <summary>How long a begun, uncompleted step keeps its owner. Longer than the longest tool call.</summary>
    public static readonly TimeSpan DefaultBeginLease = TimeSpan.FromMinutes(5);

    private readonly IMongoCollection<RunStepIdempotencyRecord> _records;
    private readonly TimeSpan _beginLease;

    /// <summary>Binds the store to the <c>run_step_idempotency</c> collection of <paramref name="database"/>.</summary>
    /// <param name="database">The Mongo database that owns the collection.</param>
    /// <param name="beginLease">How long a begun, uncompleted step keeps its owner; <see cref="DefaultBeginLease"/> when <see langword="null"/>.</param>
    public MongoRunStepIdempotencyStore(IMongoDatabase database, TimeSpan? beginLease = null)
    {
        _records = database.GetCollection<RunStepIdempotencyRecord>("run_step_idempotency");
        _beginLease = beginLease ?? DefaultBeginLease;
    }

    /// <inheritdoc/>
    /// <remarks>Creates the unique index on (run, step type, step key) and an index on <c>CompletedAt</c> used by retention.</remarks>
    public async Task MigrateAsync(CancellationToken cancellationToken)
    {
        var uniqueKeys = Builders<RunStepIdempotencyRecord>.IndexKeys
            .Ascending(record => record.RunId)
            .Ascending(record => record.StepType)
            .Ascending(record => record.StepKey);
        await _records.Indexes.CreateOneAsync(
            new CreateIndexModel<RunStepIdempotencyRecord>(
                uniqueKeys,
                new CreateIndexOptions { Unique = true }),
            cancellationToken: cancellationToken);

        // Retention deletes completed rows by completion time.
        await _records.Indexes.CreateOneAsync(
            new CreateIndexModel<RunStepIdempotencyRecord>(
                Builders<RunStepIdempotencyRecord>.IndexKeys.Ascending(record => record.CompletedAt)),
            cancellationToken: cancellationToken);
    }

    /// <inheritdoc/>
    /// <remarks>Returns <see langword="true"/> when the row was inserted, or when an existing uncompleted row whose begin time is older than the begin lease was taken over with one conditional update. Returns <see langword="false"/> when the step is completed or still leased by another owner.</remarks>
    public async ValueTask<bool> TryBeginAsync(
        AgentRunId runId,
        string stepType,
        string stepKey,
        CancellationToken cancellationToken = default)
    {
        var now = DateTimeOffset.UtcNow;
        try
        {
            await _records.InsertOneAsync(
                new RunStepIdempotencyRecord(runId, stepType, stepKey, now),
                null,
                cancellationToken);
            return true;
        }
        catch (MongoWriteException ex) when (ex.WriteError?.Category == ServerErrorCategory.DuplicateKey)
        {
            // The step exists. A begun step whose lease has passed has no owner, and one conditional update takes it
            // over, so two nodes cannot both win it. A completed step never matches.
            var expired = now - _beginLease;
            var taken = await _records.UpdateOneAsync(
                record => record.RunId == runId
                    && record.StepType == stepType
                    && record.StepKey == stepKey
                    && !record.Completed
                    && record.CreatedAt < expired,
                Builders<RunStepIdempotencyRecord>.Update.Set(record => record.CreatedAt, now),
                cancellationToken: cancellationToken);
            return taken.ModifiedCount == 1;
        }
    }

    /// <inheritdoc/>
    /// <remarks>Marks the existing row completed with the response and error flag and stamps <c>CompletedAt</c>; does nothing when the row does not exist (no upsert).</remarks>
    public async ValueTask CompleteAsync(
        AgentRunId runId,
        string stepType,
        string stepKey,
        string response,
        bool isError,
        CancellationToken cancellationToken = default)
    {
        var update = Builders<RunStepIdempotencyRecord>.Update
            .Set(record => record.Completed, true)
            .Set(record => record.IsError, isError)
            .Set(record => record.Response, response)
            .Set(record => record.CompletedAt, DateTimeOffset.UtcNow);

        await _records.UpdateOneAsync(
            record => record.RunId == runId
                && record.StepType == stepType
                && record.StepKey == stepKey,
            update,
            new UpdateOptions { IsUpsert = false },
            cancellationToken);
    }

    /// <inheritdoc/>
    /// <remarks>Deletes only completed rows whose completion time is before <paramref name="completedBefore"/>.</remarks>
    public async ValueTask<int> RemoveExpiredAsync(DateTimeOffset completedBefore, CancellationToken cancellationToken = default)
    {
        var deleted = await _records.DeleteManyAsync(
            record => record.Completed && record.CompletedAt < completedBefore,
            cancellationToken);
        return (int)deleted.DeletedCount;
    }

    /// <inheritdoc/>
    public async ValueTask<RunStepIdempotencyRecord?> GetAsync(
        AgentRunId runId,
        string stepType,
        string stepKey,
        CancellationToken cancellationToken = default)
        => await _records.Find(
                record => record.RunId == runId
                    && record.StepType == stepType
                    && record.StepKey == stepKey)
            .FirstOrDefaultAsync(cancellationToken);

    /// <inheritdoc/>
    public async ValueTask<int> DeleteByRunsAsync(IReadOnlyCollection<AgentRunId> runIds, CancellationToken cancellationToken = default)
    {
        if (runIds.Count == 0) return 0;
        var deleted = await _records.DeleteManyAsync(
            Builders<RunStepIdempotencyRecord>.Filter.In(record => record.RunId, runIds), cancellationToken);
        return (int)Math.Min(deleted.DeletedCount, int.MaxValue);
    }
}
