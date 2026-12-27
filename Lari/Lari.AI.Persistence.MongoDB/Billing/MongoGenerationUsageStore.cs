using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Persistence.MongoDB.Migrations;
using MongoDB.Bson;
using MongoDB.Driver;

namespace Lari.AI.Persistence.MongoDB.Billing;

/// <summary>
/// MongoDB-backed <see cref="IGenerationUsageStore"/> over the <c>lari_generation_usage</c> collection (priced non-token generation usage:
/// images, video, speech and similar). Every query is scoped by tenant.
/// </summary>
/// <param name="database">The Mongo database that owns the collection.</param>
public sealed class MongoGenerationUsageStore(IMongoDatabase database) : IGenerationUsageStore, IMongoCollectionMigration
{
    private readonly IMongoCollection<GenerationUsageRecord> _records = database.GetCollection<GenerationUsageRecord>("lari_generation_usage");

    /// <inheritdoc/>
    /// <remarks>Creates the (tenant, timestamp descending) index, the <c>ix_tenant_timestamp_id</c> index for keyset paging and aggregation, and the partial unique index <c>ux_lari_generation_usage_idem</c> on (tenant, idempotency key) restricted to rows whose key is a non-empty string.</remarks>
    public async Task MigrateAsync(CancellationToken cancellationToken)
    {
        await _records.Indexes.CreateOneAsync(
            new CreateIndexModel<GenerationUsageRecord>(
                Builders<GenerationUsageRecord>.IndexKeys.Ascending(r => r.TenantId).Descending(r => r.Timestamp)),
            cancellationToken: cancellationToken);

        // Keyset paging and the daily aggregation: (tenant, timestamp, id) ascending, like the usage ledger.
        await _records.Indexes.CreateOneAsync(
            new CreateIndexModel<GenerationUsageRecord>(
                Builders<GenerationUsageRecord>.IndexKeys.Ascending(r => r.TenantId).Ascending(r => r.Timestamp).Ascending(r => r.Id),
                new CreateIndexOptions { Name = "ix_tenant_timestamp_id" }),
            cancellationToken: cancellationToken);

        // A row with an idempotency key is stored once per tenant. The filter matches non-empty strings only, so rows
        // without a key (null) stay outside the index.
        await _records.Indexes.CreateOneAsync(
            new CreateIndexModel<GenerationUsageRecord>(
                Builders<GenerationUsageRecord>.IndexKeys.Ascending(r => r.TenantId).Ascending(r => r.IdempotencyKey),
                new CreateIndexOptions<GenerationUsageRecord>
                {
                    Name = "ux_lari_generation_usage_idem",
                    Unique = true,
                    PartialFilterExpression = new BsonDocument("IdempotencyKey", new BsonDocument("$gt", string.Empty))
                }),
            cancellationToken: cancellationToken);
    }

    /// <inheritdoc/>
    /// <remarks>An unset timestamp is replaced with the current UTC time and a blank idempotency key is stored as null. A duplicate (tenant, idempotency key) is silently ignored, which makes a replay idempotent.</remarks>
    public async ValueTask RecordAsync(GenerationUsageRecord record, CancellationToken cancellationToken = default)
    {
        if (record.Timestamp == default) record = record with { Timestamp = DateTimeOffset.UtcNow };
        if (string.IsNullOrWhiteSpace(record.IdempotencyKey)) record = record with { IdempotencyKey = null };
        try
        {
            await _records.InsertOneAsync(record, cancellationToken: cancellationToken);
        }
        catch (MongoWriteException exception) when (exception.WriteError.Category == ServerErrorCategory.DuplicateKey
                                                    && record.IdempotencyKey is not null)
        {
            // The same (tenant, idempotency key) was already recorded.
        }
    }

    /// <inheritdoc />
    /// <remarks>Writes the replacements (each is idempotent by its key), then deletes the unpriced row by id and tenant.</remarks>
    public async ValueTask<bool> ReplaceUnpricedAsync(
        string tenantId, Guid unpricedId, IReadOnlyList<GenerationUsageRecord> replacements, CancellationToken cancellationToken = default)
    {
        var exists = await _records
            .Find(r => r.Id == unpricedId && r.TenantId == tenantId && r.Unpriced)
            .AnyAsync(cancellationToken);
        if (!exists) return false;
        foreach (var replacement in replacements) await RecordAsync(replacement, cancellationToken);
        var deleted = await _records.DeleteOneAsync(r => r.Id == unpricedId && r.TenantId == tenantId && r.Unpriced, cancellationToken);
        return deleted.DeletedCount > 0;
    }

    /// <inheritdoc/>
    /// <remarks>Oldest first by timestamp, capped at <paramref name="limit"/>; the optional user, provider and time bounds are inclusive.</remarks>
    public async ValueTask<IReadOnlyList<GenerationUsageRecord>> ListAsync(
        string tenantId,
        string? userId = null,
        string? providerName = null,
        DateTimeOffset? since = null,
        DateTimeOffset? until = null,
        int limit = 5_000,
        CancellationToken cancellationToken = default)
    {
        // The driver reads a limit of 0 as no limit at all.
        if (limit <= 0)
        {
            return [];
        }

        var filter = Builders<GenerationUsageRecord>.Filter.Eq(r => r.TenantId, tenantId);
        if (userId is not null) filter &= Builders<GenerationUsageRecord>.Filter.Eq(r => r.UserId, userId);
        if (providerName is not null) filter &= Builders<GenerationUsageRecord>.Filter.Eq(r => r.LineItem.ProviderName, providerName);
        if (since is not null) filter &= Builders<GenerationUsageRecord>.Filter.Gte(r => r.Timestamp, since.Value);
        if (until is not null) filter &= Builders<GenerationUsageRecord>.Filter.Lte(r => r.Timestamp, until.Value);
        return await _records.Find(filter).SortBy(r => r.Timestamp).Limit(limit).ToListAsync(cancellationToken);
    }

    /// <inheritdoc/>
    /// <remarks>Totals of the line item cost grouped by user, agent and currency over the optional inclusive window.</remarks>
    public async ValueTask<IReadOnlyList<GenerationUsageTotal>> SumAsync(
        string tenantId,
        DateTimeOffset? since = null,
        DateTimeOffset? until = null,
        CancellationToken cancellationToken = default)
    {
        var filter = Builders<GenerationUsageRecord>.Filter.Eq(r => r.TenantId, tenantId);
        if (since is not null) filter &= Builders<GenerationUsageRecord>.Filter.Gte(r => r.Timestamp, since.Value);
        if (until is not null) filter &= Builders<GenerationUsageRecord>.Filter.Lte(r => r.Timestamp, until.Value);
        var groups = await _records.Aggregate()
            .Match(filter)
            .Group(
                r => new { r.UserId, r.AgentId, r.LineItem.Currency },
                g => new { g.Key, Total = g.Sum(r => r.LineItem.TotalCost) })
            .ToListAsync(cancellationToken);
        return groups
            .Select(group => new GenerationUsageTotal(group.Key.UserId, group.Key.AgentId, group.Key.Currency, group.Total))
            .ToArray();
    }

    private static readonly AggregateOptions TimestampIndexOptions = new() { AllowDiskUse = true, Hint = new BsonString("ix_tenant_timestamp_id") };

    /// <inheritdoc/>
    /// <remarks>Keyset page ordered by (timestamp, id) ascending; throws <see cref="ArgumentOutOfRangeException"/> when <paramref name="pageSize"/> is less than 1.</remarks>
    public async ValueTask<IReadOnlyList<GenerationUsageRecord>> ListPageAsync(
        string tenantId,
        DateTimeOffset? since,
        DateTimeOffset? until,
        UsagePageCursor? after,
        int pageSize,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(pageSize, 1);
        return await _records.Find(BuildPageFilter(tenantId, since, until, after))
            .Sort(Builders<GenerationUsageRecord>.Sort.Ascending(r => r.Timestamp).Ascending(r => r.Id))
            .Limit(pageSize)
            .ToListAsync(cancellationToken);
    }

    /// <summary>The keyset predicate: the window, then strictly after the cursor in <c>(Timestamp, Id)</c> order (the same contract as the usage ledger).</summary>
    public static FilterDefinition<GenerationUsageRecord> BuildPageFilter(
        string tenantId, DateTimeOffset? since, DateTimeOffset? until, UsagePageCursor? after)
    {
        var builder = Builders<GenerationUsageRecord>.Filter;
        var filter = builder.Eq(r => r.TenantId, tenantId);
        if (since is not null) filter &= builder.Gte(r => r.Timestamp, since.Value);
        if (until is not null) filter &= builder.Lte(r => r.Timestamp, until.Value);
        if (after is not null)
        {
            filter &= builder.Gte(r => r.Timestamp, after.Timestamp)
                & (builder.Gt(r => r.Timestamp, after.Timestamp)
                    | (builder.Eq(r => r.Timestamp, after.Timestamp) & builder.Gt(r => r.Id, after.Id)));
        }

        return filter;
    }

    private static FilterDefinition<GenerationUsageRecord> BuildWindowFilter(string tenantId, DateTimeOffset since, DateTimeOffset untilExclusive)
    {
        var builder = Builders<GenerationUsageRecord>.Filter;
        return builder.Eq(r => r.TenantId, tenantId) & builder.Gte(r => r.Timestamp, since) & builder.Lt(r => r.Timestamp, untilExclusive);
    }

    private async Task<List<BsonDocument>> RunAsync(
        FilterDefinition<GenerationUsageRecord> match, IEnumerable<BsonDocument> stages, CancellationToken cancellationToken)
    {
        using var cursor = await _records.AggregateAsync(MongoUsagePipelines.Build(match, stages), TimestampIndexOptions, cancellationToken);
        return await cursor.ToListAsync(cancellationToken);
    }

    /// <inheritdoc/>
    /// <remarks>Grouped in the database over the half-open window; the result is never truncated, so <paramref name="maxRows"/> is not applied.</remarks>
    public async ValueTask<UsageAggregateResult> AggregateAsync(
        string tenantId,
        DateTimeOffset since,
        DateTimeOffset untilExclusive,
        long maxRows = 5_000_000,
        CancellationToken cancellationToken = default)
    {
        var groups = await RunAsync(BuildWindowFilter(tenantId, since, untilExclusive), [MongoUsagePipelines.GenerationGroup()], cancellationToken);
        return new UsageAggregateResult(
            UsageRollupFold.Ordered(groups.Select(group => MongoUsagePipelines.ReadGenerationRow(tenantId, group))),
            Truncated: false);
    }

    /// <inheritdoc/>
    public async ValueTask<IReadOnlyList<UsageDayCount>> CountByDayAsync(
        string tenantId,
        DateTimeOffset since,
        DateTimeOffset untilExclusive,
        CancellationToken cancellationToken = default)
    {
        var groups = await RunAsync(BuildWindowFilter(tenantId, since, untilExclusive), MongoUsagePipelines.DayCounts("Timestamp"), cancellationToken);
        return groups
            .Select(group => new UsageDayCount(
                DateOnly.ParseExact(group["_id"].AsString, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
                MongoUsagePipelines.ReadLong(group, "Rows")))
            .OrderBy(count => count.Day)
            .ToArray();
    }

    /// <inheritdoc/>
    /// <remarks>Deletes at most <paramref name="limit"/> of the tenant's oldest rows older than <paramref name="before"/> and returns the number deleted; 0 when <paramref name="limit"/> is not positive.</remarks>
    public async ValueTask<int> DeleteBeforeAsync(string tenantId, DateTimeOffset before, int limit, CancellationToken cancellationToken = default)
    {
        if (limit <= 0) return 0;
        var builder = Builders<GenerationUsageRecord>.Filter;
        var ids = await _records.Find(builder.Eq(r => r.TenantId, tenantId) & builder.Lt(r => r.Timestamp, before))
            .Sort(Builders<GenerationUsageRecord>.Sort.Ascending(r => r.Timestamp).Ascending(r => r.Id))
            .Project(r => r.Id)
            .Limit(limit)
            .ToListAsync(cancellationToken);
        return await DeleteByIdsAsync(tenantId, ids, cancellationToken);
    }

    /// <inheritdoc/>
    public bool SupportsDeleteByIds => true;

    /// <inheritdoc/>
    /// <remarks>One delete of the tenant's rows with these ids; an empty list sends nothing.</remarks>
    public async ValueTask<int> DeleteByIdsAsync(string tenantId, IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken = default)
    {
        if (ids.Count == 0) return 0;
        var builder = Builders<GenerationUsageRecord>.Filter;
        var result = await _records.DeleteManyAsync(builder.Eq(r => r.TenantId, tenantId) & builder.In(r => r.Id, ids), cancellationToken);
        return (int)result.DeletedCount;
    }
}
