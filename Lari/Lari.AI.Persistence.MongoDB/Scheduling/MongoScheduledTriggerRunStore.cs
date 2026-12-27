using Lari.AI.Core.Scheduling.Ports;
using Lari.AI.Persistence.MongoDB.Migrations;
using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Driver;

namespace Lari.AI.Persistence.MongoDB.Scheduling;

/// <summary>
/// Durable <see cref="IScheduledTriggerRunStore"/> (collection <c>scheduled_trigger_runs</c>), shared by every replica. One document
/// per (trigger, tenant) holds the last run. <see cref="TryClaimAsync"/> is one conditional upsert: it matches the document only
/// when its last run is older than the interval, and when the document exists but is not due the upsert tries to insert the same
/// <c>_id</c>, which the unique key refuses; that duplicate-key error is the "already claimed" answer. A TTL index removes the
/// documents of triggers that stopped running (<see cref="RetentionAfterInterval"/> after their interval ended).
/// </summary>
public sealed class MongoScheduledTriggerRunStore : IScheduledTriggerRunStore, IMongoCollectionMigration
{
    /// <summary>How long a document outlives the interval of its last claim before the TTL index removes it.</summary>
    public static readonly TimeSpan RetentionAfterInterval = TimeSpan.FromDays(30);

    private readonly IMongoCollection<ScheduledTriggerRunDocument> _runs;

    /// <summary>Binds the store to the <c>scheduled_trigger_runs</c> collection of <paramref name="database"/>.</summary>
    /// <param name="database">The Mongo database that owns the collection.</param>
    public MongoScheduledTriggerRunStore(IMongoDatabase database)
    {
        ArgumentNullException.ThrowIfNull(database);
        _runs = database.GetCollection<ScheduledTriggerRunDocument>("scheduled_trigger_runs");
    }

    /// <summary>The TTL index on <see cref="ScheduledTriggerRunDocument.ExpiresAtUtc"/> (expire after zero seconds).</summary>
    internal static CreateIndexModel<ScheduledTriggerRunDocument> ExpiryIndexModel { get; } = new(
        Builders<ScheduledTriggerRunDocument>.IndexKeys.Ascending(document => document.ExpiresAtUtc),
        new CreateIndexOptions { ExpireAfter = TimeSpan.Zero, Name = "ix_scheduled_trigger_runs_expires" });

    /// <inheritdoc/>
    /// <remarks>The records survive a restart, so a restarted replica asks the store instead of waiting one interval.</remarks>
    public bool IsDurable => true;

    /// <inheritdoc/>
    /// <remarks>Creates the TTL index on <c>ExpiresAtUtc</c>; the unique key is the document <c>_id</c>.</remarks>
    public Task MigrateAsync(CancellationToken cancellationToken)
        => _runs.Indexes.CreateOneAsync(ExpiryIndexModel, cancellationToken: cancellationToken);

    /// <inheritdoc/>
    public async Task<ScheduledTriggerRunRecord?> GetAsync(
        string triggerName,
        string tenantId,
        CancellationToken cancellationToken)
    {
        var key = BuildKey(triggerName, tenantId);
        var document = await _runs.Find(value => value.Id == key).FirstOrDefaultAsync(cancellationToken);
        return document?.ToRecord();
    }

    /// <inheritdoc/>
    /// <remarks>
    /// The claim is atomic across replicas. A duplicate-key error (the document exists and its last run is still inside the
    /// interval) returns <c>false</c>; any other error propagates and the dispatcher skips the pass.
    /// </remarks>
    public Task<bool> TryClaimAsync(
        string triggerName,
        string tenantId,
        DateTimeOffset startedAt,
        TimeSpan interval,
        CancellationToken cancellationToken)
        => ClaimAsync(
            ClaimFilter(triggerName, tenantId, startedAt, interval),
            ClaimUpdate(triggerName, tenantId, startedAt, interval),
            cancellationToken);

    /// <inheritdoc/>
    public Task<bool> TryClaimSinceAsync(
        string triggerName,
        string tenantId,
        DateTimeOffset startedAt,
        DateTimeOffset notBefore,
        CancellationToken cancellationToken)
        => ClaimAsync(
            ClaimSinceFilter(triggerName, tenantId, notBefore),
            ClaimUpdate(triggerName, tenantId, startedAt, TimeSpan.FromDays(1)),
            cancellationToken);

    private async Task<bool> ClaimAsync(
        FilterDefinition<ScheduledTriggerRunDocument> filter,
        UpdateDefinition<ScheduledTriggerRunDocument> update,
        CancellationToken cancellationToken)
    {
        try
        {
            await _runs.UpdateOneAsync(
                filter,
                update,
                new UpdateOptions { IsUpsert = true },
                cancellationToken);
            return true;
        }
        catch (MongoWriteException exception) when (IsDuplicateKey(exception))
        {
            return false;
        }
        catch (MongoCommandException exception) when (exception.Code == 11000)
        {
            return false;
        }
    }

    /// <inheritdoc/>
    public async Task SaveAsync(ScheduledTriggerRunRecord record, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(record);
        var key = BuildKey(record.TriggerName, record.TenantId);
        var update = Builders<ScheduledTriggerRunDocument>.Update
            .Set(value => value.TriggerName, record.TriggerName)
            .Set(value => value.TenantId, record.TenantId)
            .Set(value => value.StartedAtUtc, record.LastStartedAt.UtcDateTime)
            .Set(value => value.FinishedAtUtc, record.LastFinishedAt?.UtcDateTime)
            .Set(value => value.Outcome, record.LastOutcome.ToString())
            .Set(value => value.Error, record.LastError)
            .SetOnInsert(value => value.ExpiresAtUtc, record.LastStartedAt.UtcDateTime + RetentionAfterInterval);
        await _runs.UpdateOneAsync(
            value => value.Id == key,
            update,
            new UpdateOptions { IsUpsert = true },
            cancellationToken);
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<ScheduledTriggerRunRecord>> ListAsync(CancellationToken cancellationToken)
    {
        var documents = await _runs
            .Find(FilterDefinition<ScheduledTriggerRunDocument>.Empty)
            .SortBy(value => value.TriggerName)
            .ThenBy(value => value.TenantId)
            .ToListAsync(cancellationToken);
        return documents.Select(document => document.ToRecord()).ToArray();
    }

    internal static string BuildKey(string triggerName, string tenantId) => triggerName + "\n" + tenantId;

    /// <summary>Matches the document of the pair when its last run started at or before <c>startedAt - interval</c>.</summary>
    internal static FilterDefinition<ScheduledTriggerRunDocument> ClaimFilter(
        string triggerName,
        string tenantId,
        DateTimeOffset startedAt,
        TimeSpan interval)
    {
        var key = BuildKey(triggerName, tenantId);
        var dueBefore = (startedAt - interval).UtcDateTime;
        return Builders<ScheduledTriggerRunDocument>.Filter.Eq(value => value.Id, key)
            & Builders<ScheduledTriggerRunDocument>.Filter.Lte(value => value.StartedAtUtc, dueBefore);
    }

    /// <summary>Matches the document of the pair when its last run started before <paramref name="notBefore"/>.</summary>
    internal static FilterDefinition<ScheduledTriggerRunDocument> ClaimSinceFilter(
        string triggerName,
        string tenantId,
        DateTimeOffset notBefore)
    {
        var key = BuildKey(triggerName, tenantId);
        var boundary = notBefore.UtcDateTime;
        return Builders<ScheduledTriggerRunDocument>.Filter.Eq(value => value.Id, key)
            & Builders<ScheduledTriggerRunDocument>.Filter.Lt(value => value.StartedAtUtc, boundary);
    }

    /// <summary>Writes the running record and pushes the expiry past the interval of this claim.</summary>
    internal static UpdateDefinition<ScheduledTriggerRunDocument> ClaimUpdate(
        string triggerName,
        string tenantId,
        DateTimeOffset startedAt,
        TimeSpan interval)
        => Builders<ScheduledTriggerRunDocument>.Update
            .Set(value => value.TriggerName, triggerName)
            .Set(value => value.TenantId, tenantId)
            .Set(value => value.StartedAtUtc, startedAt.UtcDateTime)
            .Set(value => value.FinishedAtUtc, null)
            .Set(value => value.Outcome, ScheduledTriggerOutcome.Running.ToString())
            .Set(value => value.Error, null)
            .Set(value => value.ExpiresAtUtc, startedAt.UtcDateTime + interval + RetentionAfterInterval);

    private static bool IsDuplicateKey(MongoWriteException exception)
        => exception.WriteError?.Category == ServerErrorCategory.DuplicateKey;
}

/// <summary>The stored form of a <see cref="ScheduledTriggerRunRecord"/>.</summary>
internal sealed class ScheduledTriggerRunDocument
{
    [BsonId]
    public required string Id { get; init; }

    public required string TriggerName { get; init; }

    public required string TenantId { get; init; }

    public DateTime StartedAtUtc { get; init; }

    public DateTime? FinishedAtUtc { get; init; }

    public required string Outcome { get; init; }

    public string? Error { get; init; }

    public DateTime ExpiresAtUtc { get; init; }

    public static ScheduledTriggerRunDocument FromRecord(ScheduledTriggerRunRecord record, TimeSpan retention) => new()
    {
        Id = MongoScheduledTriggerRunStore.BuildKey(record.TriggerName, record.TenantId),
        TriggerName = record.TriggerName,
        TenantId = record.TenantId,
        StartedAtUtc = record.LastStartedAt.UtcDateTime,
        FinishedAtUtc = record.LastFinishedAt?.UtcDateTime,
        Outcome = record.LastOutcome.ToString(),
        Error = record.LastError,
        ExpiresAtUtc = record.LastStartedAt.UtcDateTime + retention,
    };

    public ScheduledTriggerRunRecord ToRecord() => new(
        TriggerName,
        TenantId,
        new DateTimeOffset(DateTime.SpecifyKind(StartedAtUtc, DateTimeKind.Utc)),
        FinishedAtUtc is { } finished ? new DateTimeOffset(DateTime.SpecifyKind(finished, DateTimeKind.Utc)) : null,
        Enum.TryParse<ScheduledTriggerOutcome>(Outcome, out var outcome) ? outcome : ScheduledTriggerOutcome.Failed,
        Error);
}
