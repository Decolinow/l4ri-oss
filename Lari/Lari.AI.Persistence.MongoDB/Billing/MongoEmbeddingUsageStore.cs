using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Persistence.MongoDB.Migrations;
using MongoDB.Bson;
using MongoDB.Driver;

namespace Lari.AI.Persistence.MongoDB.Billing;

/// <summary>
/// MongoDB-backed <see cref="IEmbeddingUsageStore"/> (collection
/// <c>lari_embedding_usage</c>) with a tenant+timestamp index to serve the
/// budget and analytics window queries.
/// </summary>
public sealed class MongoEmbeddingUsageStore : IEmbeddingUsageStore, IMongoCollectionMigration
{
    private readonly IMongoCollection<EmbeddingUsageRecord> _records;

    /// <summary>Binds the store to the <c>lari_embedding_usage</c> collection of <paramref name="database"/>.</summary>
    /// <param name="database">The Mongo database that owns the collection.</param>
    public MongoEmbeddingUsageStore(IMongoDatabase database)
    {
        _records = database.GetCollection<EmbeddingUsageRecord>("lari_embedding_usage");
    }

    /// <inheritdoc/>
    /// <remarks>Creates the (tenant, timestamp descending) index and the <c>ix_tenant_timestamp_id</c> index on (tenant, timestamp, id) that serves keyset paging and the aggregations.</remarks>
    public async Task MigrateAsync(CancellationToken cancellationToken)
    {
        await _records.Indexes.CreateManyAsync(
            [
                new CreateIndexModel<EmbeddingUsageRecord>(
                    Builders<EmbeddingUsageRecord>.IndexKeys
                        .Ascending(r => r.TenantId)
                        .Descending(r => r.Timestamp)),
                // Keyset paging of the usage analytics report: (tenant, timestamp, id) ascending.
                new CreateIndexModel<EmbeddingUsageRecord>(
                    Builders<EmbeddingUsageRecord>.IndexKeys
                        .Ascending(r => r.TenantId)
                        .Ascending(r => r.Timestamp)
                        .Ascending(r => r.Id),
                    new CreateIndexOptions { Name = "ix_tenant_timestamp_id" })
            ],
            cancellationToken);
    }

    /// <inheritdoc/>
    /// <remarks>A duplicate row id is treated as already stored (a replayed ledger outbox), so the call is idempotent.</remarks>
    public async ValueTask RecordAsync(
        EmbeddingUsageRecord record,
        CancellationToken cancellationToken = default)
    {
        try
        {
            await _records.InsertOneAsync(record, cancellationToken: cancellationToken);
        }
        catch (MongoWriteException exception) when (exception.WriteError.Category == ServerErrorCategory.DuplicateKey)
        {
            // The same row id again (a replay of the ledger outbox after the first write got through): already stored.
        }
    }

    /// <inheritdoc/>
    /// <remarks>Oldest first by timestamp, capped at <paramref name="limit"/>; the optional user, agent and time bounds are inclusive.</remarks>
    public async ValueTask<IReadOnlyList<EmbeddingUsageRecord>> ListAsync(
        string tenantId,
        string? userId = null,
        string? agentId = null,
        DateTimeOffset? since = null,
        DateTimeOffset? until = null,
        int limit = 5000,
        CancellationToken cancellationToken = default)
    {
        // The driver reads a limit of 0 as no limit at all.
        if (limit <= 0)
        {
            return [];
        }

        var filter = Builders<EmbeddingUsageRecord>.Filter.Eq(r => r.TenantId, tenantId);
        if (userId is not null)
        {
            filter &= Builders<EmbeddingUsageRecord>.Filter.Eq(r => r.UserId, userId);
        }

        if (agentId is not null)
        {
            filter &= Builders<EmbeddingUsageRecord>.Filter.Eq(r => r.AgentId, agentId);
        }

        if (since is not null)
        {
            filter &= Builders<EmbeddingUsageRecord>.Filter.Gte(r => r.Timestamp, since.Value);
        }

        if (until is not null)
        {
            filter &= Builders<EmbeddingUsageRecord>.Filter.Lte(r => r.Timestamp, until.Value);
        }

        return await _records.Find(filter)
            .SortBy(r => r.Timestamp)
            .Limit(limit)
            .ToListAsync(cancellationToken);
    }

    /// <inheritdoc/>
    /// <remarks>Rows of the tenant whose <c>BrandId</c> equals <paramref name="brandId"/> exactly (a stored id is compared as written; rows written before the field existed have none and never match), oldest first.</remarks>
    public async ValueTask<IReadOnlyList<EmbeddingUsageRecord>> ListByBrandAsync(
        string tenantId,
        string brandId,
        DateTimeOffset? since = null,
        DateTimeOffset? until = null,
        int limit = 5000,
        CancellationToken cancellationToken = default)
    {
        // The driver reads a limit of 0 as no limit at all.
        if (limit <= 0)
        {
            return [];
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(brandId);
        var filters = Builders<EmbeddingUsageRecord>.Filter;
        var filter = filters.Eq(r => r.TenantId, tenantId) & filters.Eq(r => r.BrandId, brandId);
        if (since is not null) filter &= filters.Gte(r => r.Timestamp, since.Value);
        if (until is not null) filter &= filters.Lte(r => r.Timestamp, until.Value);
        return await _records.Find(filter).SortBy(r => r.Timestamp).Limit(limit).ToListAsync(cancellationToken);
    }

    /// <summary>The filter of <see cref="SumCostByRunAsync"/>: the tenant's priced rows of the listed runs.</summary>
    internal static FilterDefinition<EmbeddingUsageRecord> RunCostFilter(
        string tenantId, IReadOnlyCollection<string> runIds, DateTimeOffset since, DateTimeOffset until)
    {
        // The time window comes first: it is what the existing (tenant, timestamp) index serves, so no index is added to the hot ledger write path.
        var filters = Builders<EmbeddingUsageRecord>.Filter;
        return filters.And(
            filters.Eq(r => r.TenantId, tenantId),
            filters.Gte(r => r.Timestamp, since),
            filters.Lte(r => r.Timestamp, until),
            filters.In(r => r.RunId, runIds),
            filters.Ne(r => r.Cost, null));
    }

    /// <summary>The group of <see cref="SumCostByRunAsync"/>: one document per run and currency with the cost and whether a row was estimated.</summary>
    internal static BsonDocument RunCostGroup()
        => new("$group", new BsonDocument
        {
            { "_id", new BsonDocument { { "Run", "$RunId" }, { "Currency", "$Currency" } } },
            { "Cost", new BsonDocument("$sum", "$Cost") },
            { "Estimated", new BsonDocument("$max", new BsonDocument("$cond", new BsonArray { new BsonDocument("$eq", new BsonArray { "$IsEstimated", true }), 1, 0 })) }
        });

    /// <inheritdoc/>
    /// <remarks>Sums the cost of the tenant's priced rows (non-null cost) for the listed runs inside the window, grouped by run and currency; a missing or blank currency is reported as <c>USD</c>. Returns an empty list without querying when <paramref name="runIds"/> is empty.</remarks>
    public async ValueTask<IReadOnlyList<RunCostSummary>> SumCostByRunAsync(
        string tenantId,
        IReadOnlyCollection<string> runIds,
        DateTimeOffset since,
        DateTimeOffset until,
        CancellationToken cancellationToken = default)
    {
        if (runIds.Count == 0) return [];
        using var cursor = await _records.AggregateAsync(
            MongoUsagePipelines.Build(RunCostFilter(tenantId, runIds, since, until), [RunCostGroup()]), cancellationToken: cancellationToken);
        var sums = new List<RunCostSummary>();
        foreach (var row in await cursor.ToListAsync(cancellationToken))
        {
            var key = row["_id"].AsBsonDocument;
            if (!key.TryGetValue("Run", out var run) || !run.IsString) continue;
            var currency = key.TryGetValue("Currency", out var value) && value.IsString && !string.IsNullOrWhiteSpace(value.AsString) ? value.AsString.Trim() : "USD";
            sums.Add(new RunCostSummary(run.AsString, currency, MongoUsagePipelines.ReadDecimal(row, "Cost"), MongoUsagePipelines.ReadLong(row, "Estimated") > 0));
        }

        return sums;
    }

    /// <inheritdoc/>
    /// <remarks>Keyset page ordered by (timestamp, id) ascending; throws <see cref="ArgumentOutOfRangeException"/> when <paramref name="pageSize"/> is less than 1.</remarks>
    public async ValueTask<IReadOnlyList<EmbeddingUsageRecord>> ListPageAsync(
        string tenantId,
        DateTimeOffset? since,
        DateTimeOffset? until,
        UsagePageCursor? after,
        int pageSize,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(pageSize, 1);
        return await _records.Find(BuildPageFilter(tenantId, since, until, after))
            .Sort(Builders<EmbeddingUsageRecord>.Sort.Ascending(r => r.Timestamp).Ascending(r => r.Id))
            .Limit(pageSize)
            .ToListAsync(cancellationToken);
    }

    /// <summary>
    /// The keyset predicate: the window, then strictly after the cursor in <c>(Timestamp, Id)</c> order. The extra
    /// <c>Timestamp &gt;= cursor</c> term bounds the index range so the <c>$or</c> is only a residual check.
    /// </summary>
    public static FilterDefinition<EmbeddingUsageRecord> BuildPageFilter(
        string tenantId, DateTimeOffset? since, DateTimeOffset? until, UsagePageCursor? after)
    {
        var builder = Builders<EmbeddingUsageRecord>.Filter;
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

    private static readonly AggregateOptions TimestampIndexOptions = new() { AllowDiskUse = true, Hint = new BsonString("ix_tenant_timestamp_id") };

    /// <summary>The time window: <c>since</c> inclusive, <c>untilExclusive</c> exclusive (a comparison of the whole <c>Timestamp</c> field, which the index serves).</summary>
    public static FilterDefinition<EmbeddingUsageRecord> BuildWindowFilter(string tenantId, DateTimeOffset? since, DateTimeOffset? untilExclusive)
    {
        var builder = Builders<EmbeddingUsageRecord>.Filter;
        var filter = builder.Eq(r => r.TenantId, tenantId);
        if (since is not null) filter &= builder.Gte(r => r.Timestamp, since.Value);
        if (untilExclusive is not null) filter &= builder.Lt(r => r.Timestamp, untilExclusive.Value);
        return filter;
    }

    private async Task<List<BsonDocument>> RunAsync(
        FilterDefinition<EmbeddingUsageRecord> match, IEnumerable<BsonDocument> stages, CancellationToken cancellationToken)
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
        // The grouping happens in the database; the number of result rows is bounded by days x dimension tuples, so maxRows does not apply.
        var groups = await RunAsync(BuildWindowFilter(tenantId, since, untilExclusive), [MongoUsagePipelines.LedgerGroup()], cancellationToken);
        return new UsageAggregateResult(
            UsageRollupFold.Ordered(groups.Select(group => MongoUsagePipelines.ReadLedgerRow(tenantId, group))),
            Truncated: false);
    }

    /// <inheritdoc/>
    /// <remarks>Grouped in the database over the half-open window; the result is never truncated, so <paramref name="maxRows"/> is not applied.</remarks>
    public async ValueTask<UsageReconciliationAggregate> AggregateForReconciliationAsync(
        string tenantId,
        DateTimeOffset since,
        DateTimeOffset untilExclusive,
        long maxRows = 5_000_000,
        CancellationToken cancellationToken = default)
    {
        var groups = await RunAsync(BuildWindowFilter(tenantId, since, untilExclusive), [ReconciliationGroup()], cancellationToken);
        var rows = groups.Select(group =>
        {
            var key = group["_id"].AsBsonDocument;
            return new UsageReconciliationRow(
                MongoUsagePipelines.ReadText(key, "Run"),
                (EmbeddingUsagePurpose)key["Purpose"].ToInt32(),
                MongoUsagePipelines.ReadText(key, "Currency"),
                MongoUsagePipelines.ReadDecimal(group, "Cost"),
                MongoUsagePipelines.ReadLong(group, "Calls"),
                MongoUsagePipelines.ReadLong(group, "UnpricedCalls"));
        });
        return new UsageReconciliationAggregate(UsageReconciliationFold.Ordered(rows), Truncated: false);
    }

    /// <summary>The group of <see cref="AggregateForReconciliationAsync"/>; the rules are those of <see cref="UsageReconciliationFold"/>.</summary>
    private static BsonDocument ReconciliationGroup()
    {
        static BsonDocument BlankOr(BsonValue value, BsonValue whenBlank)
            => new("$let", new BsonDocument
            {
                { "vars", new BsonDocument("v", value) },
                { "in", new BsonDocument("$cond", new BsonArray { new BsonDocument("$eq", new BsonArray { "$$v", string.Empty }), whenBlank, "$$v" }) }
            });

        return new BsonDocument("$group", new BsonDocument
        {
            {
                "_id", new BsonDocument
                {
                    { "Run", BlankOr(MongoUsagePipelines.Normalize("RootRunId"), MongoUsagePipelines.Normalize("RunId")) },
                    { "Purpose", "$Purpose" },
                    { "Currency", BlankOr(MongoUsagePipelines.Normalize("Currency"), UsageRollupRow.DefaultCurrency) }
                }
            },
            { "Cost", new BsonDocument("$sum", "$Cost") },
            { "Calls", new BsonDocument("$sum", 1) },
            {
                "UnpricedCalls", new BsonDocument("$sum", new BsonDocument("$cond", new BsonArray
                {
                    new BsonDocument("$eq", new BsonArray { new BsonDocument("$ifNull", new BsonArray { "$Cost", BsonNull.Value }), BsonNull.Value }),
                    1,
                    0
                }))
            }
        });
    }

    /// <inheritdoc/>
    /// <remarks>Totals per user, agent and currency over the window, excluding rows whose purpose is <c>GenerationUnpriced</c>.</remarks>
    public ValueTask<IReadOnlyList<UsageLedgerTotal>> SumAsync(
        string tenantId,
        DateTimeOffset? since = null,
        DateTimeOffset? untilExclusive = null,
        CancellationToken cancellationToken = default)
        => SumMatchingAsync(BuildSumFilter(tenantId, since, untilExclusive), cancellationToken);

    /// <inheritdoc/>
    /// <remarks>The <see cref="SumAsync"/> group over the rows whose <c>BrandId</c> equals <paramref name="brandId"/> exactly (compared as written, like <see cref="ListByBrandAsync"/>).</remarks>
    public ValueTask<IReadOnlyList<UsageLedgerTotal>> SumByBrandAsync(
        string tenantId,
        string brandId,
        DateTimeOffset? since = null,
        DateTimeOffset? untilExclusive = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(brandId);
        return SumMatchingAsync(BrandSumFilter(tenantId, brandId, since, untilExclusive), cancellationToken);
    }

    /// <summary>The filter of <see cref="SumByBrandAsync"/>: the rows of <see cref="SumAsync"/> that carry the brand.</summary>
    internal static FilterDefinition<EmbeddingUsageRecord> BrandSumFilter(
        string tenantId, string brandId, DateTimeOffset? since, DateTimeOffset? untilExclusive)
        => BuildSumFilter(tenantId, since, untilExclusive) & Builders<EmbeddingUsageRecord>.Filter.Eq(r => r.BrandId, brandId);

    private static FilterDefinition<EmbeddingUsageRecord> BuildSumFilter(string tenantId, DateTimeOffset? since, DateTimeOffset? untilExclusive)
        => BuildWindowFilter(tenantId, since, untilExclusive)
            & Builders<EmbeddingUsageRecord>.Filter.Ne(r => r.Purpose, EmbeddingUsagePurpose.GenerationUnpriced);

    private async ValueTask<IReadOnlyList<UsageLedgerTotal>> SumMatchingAsync(
        FilterDefinition<EmbeddingUsageRecord> filter, CancellationToken cancellationToken)
    {
        var groups = await RunAsync(filter, [MongoUsagePipelines.SumGroup()], cancellationToken);
        return groups
            .Select(group =>
            {
                var key = group["_id"].AsBsonDocument;
                var user = MongoUsagePipelines.ReadText(key, "UserId");
                var agent = MongoUsagePipelines.ReadText(key, "AgentId");
                return new UsageLedgerTotal(
                    user.Length == 0 ? null : user,
                    agent.Length == 0 ? null : agent,
                    MongoUsagePipelines.ReadText(key, "Currency"),
                    MongoUsagePipelines.ReadLong(group, "Tokens"),
                    MongoUsagePipelines.ReadDecimal(group, "Cost"),
                    MongoUsagePipelines.ReadLong(group, "CacheReadTokens"),
                    MongoUsagePipelines.ReadLong(group, "CacheWriteTokens"));
            })
            .ToArray();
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
    /// <remarks>Reads the oldest and the newest row by timestamp for the tenant; <see langword="null"/> when the tenant has no rows.</remarks>
    public async ValueTask<UsageLedgerBounds?> GetBoundsAsync(string tenantId, CancellationToken cancellationToken = default)
    {
        var filter = Builders<EmbeddingUsageRecord>.Filter.Eq(r => r.TenantId, tenantId);
        var oldest = await _records.Find(filter).Sort(Builders<EmbeddingUsageRecord>.Sort.Ascending(r => r.Timestamp))
            .Limit(1).FirstOrDefaultAsync(cancellationToken);
        if (oldest is null) return null;
        var newest = await _records.Find(filter).Sort(Builders<EmbeddingUsageRecord>.Sort.Descending(r => r.Timestamp))
            .Limit(1).FirstOrDefaultAsync(cancellationToken);
        return new UsageLedgerBounds(oldest.Timestamp, (newest ?? oldest).Timestamp);
    }

    /// <inheritdoc/>
    /// <remarks>Applies the updates in unordered bulk batches of 1000, scoped to the tenant; the returned count is the number of rows matched.</remarks>
    public async ValueTask<int> UpdateCostsAsync(
        string tenantId,
        IReadOnlyList<UsageCostUpdate> updates,
        DateTimeOffset repricedAt,
        CancellationToken cancellationToken = default)
    {
        var changed = 0;
        foreach (var batch in updates.Chunk(1000))
        {
            var models = batch.Select(update => (WriteModel<EmbeddingUsageRecord>)new UpdateOneModel<EmbeddingUsageRecord>(
                Builders<EmbeddingUsageRecord>.Filter.Eq(r => r.Id, update.Id)
                    & Builders<EmbeddingUsageRecord>.Filter.Eq(r => r.TenantId, tenantId),
                Builders<EmbeddingUsageRecord>.Update
                    .Set(r => r.Cost, update.Cost)
                    .Set(r => r.Currency, update.Currency)
                    .Set(r => r.RepricedAt, repricedAt))).ToList();
            var result = await _records.BulkWriteAsync(models, new BulkWriteOptions { IsOrdered = false }, cancellationToken);
            changed += (int)result.MatchedCount;
        }

        return changed;
    }

    /// <inheritdoc/>
    /// <remarks>Deletes at most <paramref name="limit"/> of the tenant's oldest rows older than <paramref name="before"/> and returns the number deleted; 0 when <paramref name="limit"/> is not positive.</remarks>
    public async ValueTask<int> DeleteBeforeAsync(string tenantId, DateTimeOffset before, int limit, CancellationToken cancellationToken = default)
    {
        if (limit <= 0) return 0;
        var ids = await _records.Find(BuildWindowFilter(tenantId, null, before))
            .Sort(Builders<EmbeddingUsageRecord>.Sort.Ascending(r => r.Timestamp).Ascending(r => r.Id))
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
        var result = await _records.DeleteManyAsync(
            Builders<EmbeddingUsageRecord>.Filter.Eq(r => r.TenantId, tenantId) & Builders<EmbeddingUsageRecord>.Filter.In(r => r.Id, ids),
            cancellationToken);
        return (int)result.DeletedCount;
    }
}
