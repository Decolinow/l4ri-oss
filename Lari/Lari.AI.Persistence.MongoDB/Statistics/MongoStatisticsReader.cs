using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Conversations.Domain;
using Lari.AI.Core.Status.Domain;
using Lari.AI.Persistence.MongoDB.Billing;
using Lari.AI.Persistence.MongoDB.Runs;
using MongoDB.Bson;
using MongoDB.Driver;

namespace Lari.AI.Persistence.MongoDB.Statistics;

/// <summary>The commands the statistics source needs, behind a seam so the mapping and the failure handling run without a server.</summary>
internal interface IMongoStatisticsReader
{
    Task<BsonDocument> DbStatsAsync(CancellationToken cancellationToken);

    Task<IReadOnlyList<string>> CollectionNamesAsync(CancellationToken cancellationToken);

    /// <summary>The <c>$collStats</c> reply with <c>storageStats</c> of one collection, null when it returned nothing.</summary>
    Task<BsonDocument?> CollStatsAsync(string collection, CancellationToken cancellationToken);

    /// <summary>The rows of the tenant in a dataset (<c>ledger</c>, <c>runs</c> or <c>sessions</c>) with their growth per day in the window.</summary>
    Task<TenantDatasetFigures> DatasetAsync(
        string key, string tenantId, DateTimeOffset since, DateTimeOffset untilExclusive, CancellationToken cancellationToken);
}

/// <summary>
/// The real commands. Every one carries <c>maxTime</c>, and the per-day and oldest queries use the tenant and timestamp indexes the stores
/// create (<c>lari_embedding_usage</c>, <c>lari_generation_usage</c>, <c>chat_sessions</c> and <c>agent_runs</c>), so they do not scan the collection.
/// </summary>
internal sealed class MongoStatisticsReader(IMongoDatabase database, TimeSpan maxTime) : IMongoStatisticsReader
{
    public Task<BsonDocument> DbStatsAsync(CancellationToken cancellationToken)
        => database.RunCommandAsync<BsonDocument>(
            new BsonDocument { { "dbStats", 1 }, { "maxTimeMS", (long)maxTime.TotalMilliseconds } },
            cancellationToken: cancellationToken);

    public async Task<IReadOnlyList<string>> CollectionNamesAsync(CancellationToken cancellationToken)
    {
        var options = new ListCollectionNamesOptions { Filter = new BsonDocument("type", "collection") };
        using var cursor = await database.ListCollectionNamesAsync(options, cancellationToken);
        return await cursor.ToListAsync(cancellationToken);
    }

    public async Task<BsonDocument?> CollStatsAsync(string collection, CancellationToken cancellationToken)
    {
        var pipeline = new[] { new BsonDocument("$collStats", new BsonDocument("storageStats", new BsonDocument())) };
        using var cursor = await database.GetCollection<BsonDocument>(collection)
            .AggregateAsync<BsonDocument>(pipeline, new AggregateOptions { MaxTime = maxTime }, cancellationToken);
        return (await cursor.ToListAsync(cancellationToken)).FirstOrDefault();
    }

    public async Task<TenantDatasetFigures> DatasetAsync(
        string key, string tenantId, DateTimeOffset since, DateTimeOffset untilExclusive, CancellationToken cancellationToken)
    {
        if (key == StorageTenantActivity.LedgerKey)
        {
            var embeddings = await FiguresAsync<EmbeddingUsageRecord>(
                database.GetCollection<EmbeddingUsageRecord>("lari_embedding_usage"), key, tenantId, since, untilExclusive,
                r => r.TenantId, r => r.Timestamp, "Timestamp", cancellationToken);
            var generations = await FiguresAsync<GenerationUsageRecord>(
                database.GetCollection<GenerationUsageRecord>("lari_generation_usage"), key, tenantId, since, untilExclusive,
                r => r.TenantId, r => r.Timestamp, "Timestamp", cancellationToken);
            return Merge(embeddings, generations);
        }

        return key switch
        {
            StorageTenantActivity.RunsKey => await FiguresAsync<MongoAgentRun>(
                database.GetCollection<MongoAgentRun>("agent_runs"), key, tenantId, since, untilExclusive,
                r => r.TenantId, r => r.CreatedAt, "CreatedAt", cancellationToken),
            StorageTenantActivity.SessionsKey => await FiguresAsync<ChatSession>(
                database.GetCollection<ChatSession>("chat_sessions"), key, tenantId, since, untilExclusive,
                r => r.TenantId, r => r.CreatedAt, "CreatedAt", cancellationToken),
            _ => throw new ArgumentOutOfRangeException(nameof(key), key, "Unknown dataset.")
        };
    }

    private async Task<TenantDatasetFigures> FiguresAsync<T>(
        IMongoCollection<T> collection,
        string key,
        string tenantId,
        DateTimeOffset since,
        DateTimeOffset untilExclusive,
        System.Linq.Expressions.Expression<Func<T, string>> tenantField,
        System.Linq.Expressions.Expression<Func<T, DateTimeOffset>> timeField,
        string timeFieldName,
        CancellationToken cancellationToken)
    {
        var filter = Builders<T>.Filter;
        var tenant = filter.Eq(tenantField, tenantId);
        var rows = await collection.CountDocumentsAsync(tenant, new CountOptions { MaxTime = maxTime }, cancellationToken);

        var first = await collection.Find(tenant, new FindOptions { MaxTime = maxTime })
            .Sort(Builders<T>.Sort.Ascending(timeFieldName))
            .Project<BsonDocument>(Builders<T>.Projection.Include(timeFieldName).Exclude("_id"))
            .Limit(1)
            .FirstOrDefaultAsync(cancellationToken);

        var window = tenant & filter.Gte(timeField, since) & filter.Lt(timeField, untilExclusive);
        using var cursor = await collection.AggregateAsync(
            MongoUsagePipelines.Build(window, MongoUsagePipelines.DayCounts(timeFieldName)),
            new AggregateOptions { MaxTime = maxTime }, cancellationToken);
        var days = await cursor.ToListAsync(cancellationToken);

        return new TenantDatasetFigures(
            key, StorageTenantActivity.LabelOf(key), rows, ReadOldest(first, timeFieldName),
            days.ToDictionary(group => MongoUsagePipelines.ReadDay(new BsonDocument("Day", group["_id"])), group => MongoUsagePipelines.ReadLong(group, "Rows")));
    }

    /// <summary>The oldest timestamp: the stores write a <c>DateTimeOffset</c> as <c>{ DateTime (UTC), Ticks, Offset }</c>.</summary>
    private static DateTimeOffset? ReadOldest(BsonDocument? document, string field)
    {
        if (document is null || !document.TryGetValue(field, out var value))
        {
            return null;
        }

        if (value.IsBsonDocument && value.AsBsonDocument.TryGetValue("DateTime", out var date) && date.IsValidDateTime)
        {
            return new DateTimeOffset(date.ToUniversalTime(), TimeSpan.Zero);
        }

        return value.IsValidDateTime ? new DateTimeOffset(value.ToUniversalTime(), TimeSpan.Zero) : null;
    }

    private static TenantDatasetFigures Merge(TenantDatasetFigures first, TenantDatasetFigures second)
    {
        var perDay = new Dictionary<DateOnly, long>(first.PerDay);
        foreach (var (day, count) in second.PerDay)
        {
            perDay[day] = perDay.GetValueOrDefault(day) + count;
        }

        var oldest = (first.Oldest, second.Oldest) switch
        {
            (null, var other) => other,
            (var one, null) => one,
            var (one, other) => one < other ? one : other
        };
        return first with { Rows = first.Rows + second.Rows, Oldest = oldest, PerDay = perDay };
    }
}
