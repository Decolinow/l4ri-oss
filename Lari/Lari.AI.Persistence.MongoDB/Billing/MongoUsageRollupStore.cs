using System.Globalization;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Persistence.MongoDB.Migrations;
using MongoDB.Bson;
using MongoDB.Driver;

namespace Lari.AI.Persistence.MongoDB.Billing;

/// <summary>
/// Durable <see cref="IUsageRollupStore"/> in MongoDB: <b>one head document per tenant and day</b> (<c>_id = "tenant|yyyy-MM-dd"</c>).
/// A day of up to <see cref="MaxRowsPerDocument"/> rows lives in that document. A larger day is split: its rows go to part documents of a
/// new generation first, and then one atomic write of the head switches readers to them, so a reader never sees half a day on a
/// standalone server (no multi-document transaction is needed). The parts of the version replaced last are kept for readers that still
/// hold its head and are removed by the next replace. A day with more than <see cref="MaxRowsPerDay"/> rows is refused.
/// </summary>
public sealed class MongoUsageRollupStore : IUsageRollupStore, IMongoCollectionMigration
{
    /// <summary>The most rows one rolled day may hold, far beyond any realistic cardinality; it bounds what a report reads into memory.</summary>
    public const int MaxRowsPerDay = 400_000;

    /// <summary>The most rows one document holds (a few MB), which keeps the 16 MB document limit far away.</summary>
    public const int MaxRowsPerDocument = 10_000;

    private const int ReadAttempts = 5;

    private const string DaysCollection = "lari_usage_rollups";
    private const string PartsCollection = "lari_usage_rollup_parts";
    private const string StateCollection = "lari_usage_rollup_state";
    private const string DayFormat = "yyyy-MM-dd";

    private readonly IMongoCollection<BsonDocument> _days;
    private readonly IMongoCollection<BsonDocument> _parts;
    private readonly IMongoCollection<BsonDocument> _state;

    /// <summary>Binds the store to the <c>lari_usage_rollups</c> (one head document per tenant and day), <c>lari_usage_rollup_parts</c> (the rows of large days) and <c>lari_usage_rollup_state</c> (one per tenant) collections of <paramref name="database"/>.</summary>
    /// <param name="database">The Mongo database that owns the collections.</param>
    public MongoUsageRollupStore(IMongoDatabase database)
    {
        _days = database.GetCollection<BsonDocument>(DaysCollection);
        _parts = database.GetCollection<BsonDocument>(PartsCollection);
        _state = database.GetCollection<BsonDocument>(StateCollection);
    }

    /// <inheritdoc/>
    /// <remarks>Creates the unique indexes <c>ux_tenant_day</c> on the day collection and <c>ux_tenant</c> on the state collection.</remarks>
    public async Task MigrateAsync(CancellationToken cancellationToken)
    {
        await _days.Indexes.CreateOneAsync(
            new CreateIndexModel<BsonDocument>(
                Builders<BsonDocument>.IndexKeys.Ascending("TenantId").Ascending("Day"),
                new CreateIndexOptions { Name = "ux_tenant_day", Unique = true }),
            cancellationToken: cancellationToken);
        await _state.Indexes.CreateOneAsync(
            new CreateIndexModel<BsonDocument>(
                Builders<BsonDocument>.IndexKeys.Ascending("TenantId"),
                new CreateIndexOptions { Name = "ux_tenant", Unique = true }),
            cancellationToken: cancellationToken);
    }

    /// <inheritdoc/>
    /// <remarks>Switches the day to the new rows in one operation on its head document and clears its dirty flag. Throws <see cref="InvalidOperationException"/> when the day has more than <see cref="MaxRowsPerDay"/> rows.</remarks>
    public async ValueTask ReplaceDayAsync(UsageRollupDay day, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(day);
        if (day.Rows.Count > MaxRowsPerDay)
        {
            throw new InvalidOperationException(
                $"The rollup of {day.TenantId} on {day.Day.ToString(DayFormat, CultureInfo.InvariantCulture)} has {day.Rows.Count} rows, above the limit of {MaxRowsPerDay}.");
        }

        var id = DocumentId(day.TenantId, day.Day);
        var document = new BsonDocument
        {
            { "_id", id },
            { "TenantId", day.TenantId },
            { "Day", day.Day.ToString(DayFormat, CultureInfo.InvariantCulture) },
            { "SchemaVersion", day.SchemaVersion },
            { "LedgerRows", day.LedgerRows },
            { "GenerationRows", day.GenerationRows },
            { "RolledAt", new BsonDateTime(day.RolledAt.UtcDateTime) },
            { "Dirty", false }
        };
        if (day.Rows.Count <= MaxRowsPerDocument)
        {
            document.Add("Rows", new BsonArray(day.Rows.Select(ToDocument)));
        }
        else
        {
            // The parts are written before the head names them, so a reader never reaches a part that is not there yet.
            var generation = ObjectId.GenerateNewId().ToString();
            var count = 0;
            foreach (var chunk in day.Rows.Chunk(MaxRowsPerDocument))
            {
                await _parts.InsertOneAsync(
                    new BsonDocument { { "_id", PartId(id, generation, count++) }, { "Rows", new BsonArray(chunk.Select(ToDocument)) } },
                    cancellationToken: cancellationToken);
            }

            document.Add("Generation", generation);
            document.Add("Parts", count);
        }

        // One atomic write that keeps a note of the version it replaces; $literal keeps a text that starts with "$" from being read as a field path.
        var replaced = await _days.FindOneAndUpdateAsync(
            Builders<BsonDocument>.Filter.Eq("_id", id),
            new PipelineUpdateDefinition<BsonDocument>(new[]
            {
                new BsonDocument("$replaceWith", new BsonDocument("$mergeObjects", new BsonArray
                {
                    new BsonDocument("$literal", document),
                    new BsonDocument { { "PreviousGeneration", "$Generation" }, { "PreviousParts", "$Parts" } }
                }))
            }),
            new FindOneAndUpdateOptions<BsonDocument>
            {
                IsUpsert = true,
                ReturnDocument = ReturnDocument.Before,
                Projection = Builders<BsonDocument>.Projection.Include("PreviousGeneration").Include("PreviousParts")
            },
            cancellationToken);

        // The version before the replaced one has no reader left worth keeping it for.
        if (replaced is not null && replaced.TryGetValue("PreviousGeneration", out var stale) && stale.IsString)
        {
            var ids = Enumerable.Range(0, replaced["PreviousParts"].ToInt32()).Select(index => (BsonValue)PartId(id, stale.AsString, index));
            await _parts.DeleteManyAsync(Builders<BsonDocument>.Filter.In("_id", ids), cancellationToken);
        }
    }

    /// <inheritdoc/>
    /// <remarks>Day headers (without the rows) of the tenant between the two dates, both inclusive, ordered by day.</remarks>
    public async ValueTask<IReadOnlyList<UsageRollupDayState>> ListDayStatesAsync(
        string tenantId, DateOnly from, DateOnly toInclusive, CancellationToken cancellationToken = default)
    {
        var builder = Builders<BsonDocument>.Filter;
        var filter = builder.Eq("TenantId", tenantId)
            & builder.Gte("Day", from.ToString(DayFormat, CultureInfo.InvariantCulture))
            & builder.Lte("Day", toInclusive.ToString(DayFormat, CultureInfo.InvariantCulture));
        var documents = await _days.Find(filter)
            .Project(Builders<BsonDocument>.Projection.Exclude("Rows"))
            .Sort(Builders<BsonDocument>.Sort.Ascending("Day"))
            .ToListAsync(cancellationToken);
        return documents.Select(document => ReadState(tenantId, document)).ToArray();
    }

    /// <inheritdoc/>
    /// <remarks>Reads the rows of the listed days' documents, ordered by day; days with no document contribute nothing and an empty <paramref name="days"/> returns an empty list.</remarks>
    public async ValueTask<IReadOnlyList<UsageRollupRow>> ListRowsAsync(
        string tenantId, IReadOnlyCollection<DateOnly> days, CancellationToken cancellationToken = default)
    {
        if (days.Count == 0) return [];
        var ids = days.Distinct().Select(day => (BsonValue)DocumentId(tenantId, day)).ToArray();
        for (var attempt = 1; ; attempt++)
        {
            var heads = await _days.Find(Builders<BsonDocument>.Filter.In("_id", ids))
                .Project(Builders<BsonDocument>.Projection.Include("Day").Include("Rows").Include("Generation").Include("Parts"))
                .Sort(Builders<BsonDocument>.Sort.Ascending("Day"))
                .ToListAsync(cancellationToken);
            var partIds = heads.Where(head => head.Contains("Generation"))
                .SelectMany(head => PartIds(head).Select(id => (BsonValue)id))
                .ToArray();
            var parts = partIds.Length == 0
                ? []
                : (await _parts.Find(Builders<BsonDocument>.Filter.In("_id", partIds)).ToListAsync(cancellationToken))
                    .ToDictionary(part => part["_id"].AsString, part => part["Rows"].AsBsonArray, StringComparer.Ordinal);
            // A missing part means the day was replaced twice between the two reads: the heads are read again.
            if (parts.Count != partIds.Length)
            {
                if (attempt < ReadAttempts) continue;
                throw new InvalidOperationException($"The rollups of {tenantId} kept changing while they were read.");
            }

            var rows = new List<UsageRollupRow>();
            foreach (var head in heads)
            {
                var day = DateOnly.ParseExact(head["Day"].AsString, DayFormat, CultureInfo.InvariantCulture);
                var arrays = head.Contains("Generation") ? PartIds(head).Select(id => parts[id]) : [head["Rows"].AsBsonArray];
                rows.AddRange(arrays.SelectMany(array => array).Select(item => ReadRow(tenantId, day, item.AsBsonDocument)));
            }

            return rows;
        }
    }

    /// <inheritdoc/>
    /// <remarks>
    /// The day and part documents are unwound and grouped by MongoDB, so only the totals reach the application. When a listed day is
    /// replaced while it is summed, the sum is taken again.
    /// </remarks>
    public async ValueTask<IReadOnlyList<UsageRollupSum>> SumRowsAsync(
        string tenantId, IReadOnlyCollection<DateOnly> days, CancellationToken cancellationToken = default)
    {
        if (days.Count == 0) return [];
        var sums = await ReadStableAsync(tenantId, days, AggregateSumsAsync, cancellationToken);

        // A day is split over several documents, so the two results are added once more.
        return sums
            .GroupBy(sum => (sum.Kind, sum.UserId, sum.AgentId, sum.Currency))
            .Select(group => new UsageRollupSum(
                group.Key.Kind, group.Key.UserId, group.Key.AgentId, group.Key.Currency,
                group.Sum(sum => sum.Tokens), group.Sum(sum => sum.Cost),
                group.Sum(sum => sum.CacheReadTokens), group.Sum(sum => sum.CacheWriteTokens)))
            .ToArray();
    }

    /// <inheritdoc/>
    /// <remarks>
    /// MongoDB merges the days, once per dimension tuple and once per day, so no rolled row is read into the application. A group that
    /// lives in several documents of a split day comes back once per collection; the report adds them.
    /// </remarks>
    public async ValueTask<UsageRollupMergedRows> MergeRowsAsync(
        string tenantId, IReadOnlyCollection<DateOnly> days, CancellationToken cancellationToken = default)
    {
        if (days.Count == 0) return new UsageRollupMergedRows([], []);
        var views = await ReadStableAsync(
            tenantId,
            days,
            async (collection, ids, token) =>
            {
                var totals = await AggregateAsync(collection, TotalStages(ids), token);
                var daily = await AggregateAsync(collection, DailyStages(ids), token);
                return totals.Select(result => (Daily: false, Row: ReadMergedRow(tenantId, result)))
                    .Concat(daily.Select(result => (Daily: true, Row: ReadMergedRow(tenantId, result))))
                    .ToList();
            },
            cancellationToken);
        return new UsageRollupMergedRows(
            views.Where(view => !view.Daily).Select(view => view.Row).ToArray(),
            views.Where(view => view.Daily).Select(view => view.Row).ToArray());
    }

    /// <summary>Aggregates the day documents and the part documents of the days, again when a listed day is replaced meanwhile.</summary>
    private async Task<List<T>> ReadStableAsync<T>(
        string tenantId,
        IReadOnlyCollection<DateOnly> days,
        Func<IMongoCollection<BsonDocument>, BsonValue[], CancellationToken, Task<List<T>>> aggregate,
        CancellationToken cancellationToken)
    {
        var ids = days.Distinct().Select(day => (BsonValue)DocumentId(tenantId, day)).ToArray();
        var filter = Builders<BsonDocument>.Filter.In("_id", ids);
        var versionFields = Builders<BsonDocument>.Projection.Include("Generation").Include("Parts").Include("RolledAt");
        for (var attempt = 1; attempt <= ReadAttempts; attempt++)
        {
            var heads = await _days.Find(filter).Project(versionFields).Sort(Builders<BsonDocument>.Sort.Ascending("_id")).ToListAsync(cancellationToken);
            var results = await aggregate(_days, ids, cancellationToken);
            var partIds = heads.Where(head => head.Contains("Generation"))
                .SelectMany(head => PartIds(head).Select(id => (BsonValue)id))
                .ToArray();
            if (partIds.Length > 0) results.AddRange(await aggregate(_parts, partIds, cancellationToken));

            var after = await _days.Find(filter).Project(versionFields).Sort(Builders<BsonDocument>.Sort.Ascending("_id")).ToListAsync(cancellationToken);
            if (heads.SequenceEqual(after)) return results;
        }

        throw new InvalidOperationException($"The rollups of {tenantId} kept changing while they were summed.");
    }

    private static async Task<List<BsonDocument>> AggregateAsync(
        IMongoCollection<BsonDocument> collection, BsonDocument[] stages, CancellationToken cancellationToken)
    {
        var pipeline = PipelineDefinition<BsonDocument, BsonDocument>.Create(stages);
        return await (await collection.AggregateAsync(pipeline, new AggregateOptions { AllowDiskUse = true }, cancellationToken))
            .ToListAsync(cancellationToken);
    }

    /// <summary>The fields a merged row is grouped on in <see cref="TotalStages"/>.</summary>
    private static readonly string[] Dimensions =
        ["Kind", "UserId", "AgentId", "Provider", "Model", "Purpose", "Executor", "Operation", "Currency"];

    private static readonly string[] Counters =
    [
        "Calls", "Tokens", "InputTokens", "OutputTokens", "CacheReadTokens", "CacheWriteTokens", "CacheWrite1hTokens", "ReasoningTokens",
        "Cost", "UnpricedCalls", "UnavailableCalls", "EstimatedCalls", "PartialCalls", "Sessions", "Units"
    ];

    /// <summary>A row whose calls all have no price; the report counts it apart from the priced ones.</summary>
    private static BsonDocument UnpricedOnly()
        => new("$and", new BsonArray
        {
            new BsonDocument("$gt", new BsonArray { "$Rows.UnpricedCalls", 0 }),
            new BsonDocument("$gte", new BsonArray { "$Rows.UnpricedCalls", "$Rows.Calls" })
        });

    /// <summary>The unwound rows of the documents with their day: a head stores it, a part carries it in its id.</summary>
    private static BsonDocument[] UnwindStages(BsonValue[] ids)
        =>
        [
            new BsonDocument("$match", new BsonDocument("_id", new BsonDocument("$in", new BsonArray(ids)))),
            new BsonDocument("$set", new BsonDocument("Day", new BsonDocument("$ifNull", new BsonArray
            {
                "$Day",
                new BsonDocument("$arrayElemAt", new BsonArray { new BsonDocument("$split", new BsonArray { "$_id", "|" }), -3 })
            }))),
            new BsonDocument("$unwind", "$Rows")
        ];

    private static BsonDocument GroupStage(BsonDocument key, BsonDocument extra)
    {
        var group = new BsonDocument("_id", key);
        foreach (var counter in Counters) group.Add(counter, new BsonDocument("$sum", "$Rows." + counter));
        group.AddRange(extra);
        return new BsonDocument("$group", group);
    }

    /// <summary>
    /// The pipeline that merges the days into one row per dimension tuple. Of the agent names it keeps the newest day's one (the greatest
    /// on a tie) and that day, skipping rows with no name.
    /// </summary>
    internal static BsonDocument[] TotalStages(BsonValue[] ids)
    {
        var key = new BsonDocument();
        foreach (var dimension in Dimensions) key.Add(dimension, "$Rows." + dimension);
        key.Add("UnpricedOnly", UnpricedOnly());
        var named = new BsonDocument("$cond", new BsonArray
        {
            new BsonDocument("$gt", new BsonArray { "$Rows.AgentName", "" }),
            new BsonDocument { { "Day", "$Day" }, { "Name", "$Rows.AgentName" } },
            BsonNull.Value
        });
        return
        [
            .. UnwindStages(ids),
            GroupStage(key, new BsonDocument { { "LastDay", new BsonDocument("$max", "$Day") }, { "Named", new BsonDocument("$max", named) } })
        ];
    }

    /// <summary>
    /// The pipeline that merges every dimension away, one row per day and kind, without what the per-day figures leave out (the calls with
    /// no price).
    /// </summary>
    internal static BsonDocument[] DailyStages(BsonValue[] ids)
        =>
        [
            .. UnwindStages(ids),
            new BsonDocument("$match", new BsonDocument("$expr", new BsonDocument("$not", new BsonArray
            {
                new BsonDocument("$or", new BsonArray
                {
                    new BsonDocument("$and", new BsonArray
                    {
                        new BsonDocument("$eq", new BsonArray { "$Rows.Kind", (int)UsageRollupKind.Ledger }),
                        new BsonDocument("$eq", new BsonArray { "$Rows.Purpose", (int)EmbeddingUsagePurpose.GenerationUnpriced })
                    }),
                    new BsonDocument("$and", new BsonArray
                    {
                        new BsonDocument("$eq", new BsonArray { "$Rows.Kind", (int)UsageRollupKind.Generation }),
                        UnpricedOnly()
                    })
                })
            }))),
            GroupStage(new BsonDocument { { "Day", "$Day" }, { "Kind", "$Rows.Kind" } }, new BsonDocument())
        ];

    private static UsageRollupRow ReadMergedRow(string tenantId, BsonDocument result)
    {
        var key = result["_id"].AsBsonDocument;
        var named = result.TryGetValue("Named", out var value) && value.IsBsonDocument ? value.AsBsonDocument : null;
        var day = key.TryGetValue("Day", out var own) ? own : named?["Day"] ?? result["LastDay"];

        // The row is put back in the stored shape; a dimension that was merged away reads as empty (a purpose as none).
        var row = new BsonDocument(key);
        if (!row.Contains("Purpose")) row.Add("Purpose", UsageRollupRow.NoPurpose);
        foreach (var counter in Counters) row.Add(counter, result[counter]);
        row.Add("AgentName", named?["Name"] ?? string.Empty);
        return ReadRow(tenantId, DateOnly.ParseExact(day.AsString, DayFormat, CultureInfo.InvariantCulture), row);
    }

    private static async Task<List<UsageRollupSum>> AggregateSumsAsync(
        IMongoCollection<BsonDocument> collection, BsonValue[] ids, CancellationToken cancellationToken)
    {
        var results = await AggregateAsync(collection, SumStages(ids), cancellationToken);
        return results.Select(result =>
        {
            var key = result["_id"].AsBsonDocument;
            return new UsageRollupSum(
                (UsageRollupKind)key["Kind"].ToInt32(), MongoUsagePipelines.ReadText(key, "UserId"), MongoUsagePipelines.ReadText(key, "AgentId"),
                MongoUsagePipelines.ReadText(key, "Currency"), MongoUsagePipelines.ReadLong(result, "Tokens"),
                MongoUsagePipelines.ReadDecimal(result, "Cost"), MongoUsagePipelines.ReadLong(result, "CacheReadTokens"),
                MongoUsagePipelines.ReadLong(result, "CacheWriteTokens"));
        }).ToList();
    }

    /// <summary>The pipeline that merges the rows of the documents: the rule of <see cref="UsageRollupSum.Fold"/>. A split head has no rows and adds nothing.</summary>
    internal static BsonDocument[] SumStages(BsonValue[] ids)
        =>
        [
            new BsonDocument("$match", new BsonDocument("_id", new BsonDocument("$in", new BsonArray(ids)))),
            new BsonDocument("$unwind", "$Rows"),
            new BsonDocument("$match", new BsonDocument("$or", new BsonArray
            {
                new BsonDocument("Rows.Kind", (int)UsageRollupKind.Generation),
                new BsonDocument
                {
                    { "Rows.Kind", (int)UsageRollupKind.Ledger },
                    { "Rows.Purpose", new BsonDocument("$ne", (int)EmbeddingUsagePurpose.GenerationUnpriced) }
                }
            })),
            new BsonDocument("$group", new BsonDocument
            {
                {
                    "_id", new BsonDocument
                    {
                        { "Kind", "$Rows.Kind" },
                        { "UserId", "$Rows.UserId" },
                        { "AgentId", "$Rows.AgentId" },
                        { "Currency", "$Rows.Currency" }
                    }
                },
                { "Tokens", new BsonDocument("$sum", "$Rows.Tokens") },
                { "Cost", new BsonDocument("$sum", "$Rows.Cost") },
                { "CacheReadTokens", new BsonDocument("$sum", "$Rows.CacheReadTokens") },
                { "CacheWriteTokens", new BsonDocument("$sum", "$Rows.CacheWriteTokens") }
            })
        ];

    /// <inheritdoc/>
    /// <remarks>Sets the dirty flag on the tenant's existing day documents only; days with no document are ignored.</remarks>
    public async ValueTask MarkDirtyAsync(string tenantId, IReadOnlyCollection<DateOnly> days, CancellationToken cancellationToken = default)
    {
        if (days.Count == 0) return;
        var names = days.Distinct().Select(day => day.ToString(DayFormat, CultureInfo.InvariantCulture)).ToArray();
        // UpdateMany on existing documents only: a day with no state is ignored.
        await _days.UpdateManyAsync(
            Builders<BsonDocument>.Filter.Eq("TenantId", tenantId) & Builders<BsonDocument>.Filter.In("Day", names),
            Builders<BsonDocument>.Update.Set("Dirty", true),
            cancellationToken: cancellationToken);
    }

    /// <inheritdoc/>
    /// <remarks>Returns an empty state (no passes, no purge boundary) when the tenant has none stored.</remarks>
    public async ValueTask<UsageRollupTenantState> GetTenantStateAsync(string tenantId, CancellationToken cancellationToken = default)
    {
        var document = await _state.Find(Builders<BsonDocument>.Filter.Eq("TenantId", tenantId)).FirstOrDefaultAsync(cancellationToken);
        if (document is null) return new UsageRollupTenantState(tenantId, null, null, null, default);
        return new UsageRollupTenantState(
            tenantId,
            ReadInstant(document, "LastPassAt"),
            ReadInstant(document, "LastVerificationAt"),
            document.TryGetValue("RawPurgedBefore", out var purged) && purged.IsString
                ? DateOnly.ParseExact(purged.AsString, DayFormat, CultureInfo.InvariantCulture)
                : null,
            ReadInstant(document, "UpdatedAt") ?? default);
    }

    /// <inheritdoc/>
    /// <remarks>Replaces the tenant's single state document, inserting it when absent.</remarks>
    public async ValueTask SaveTenantStateAsync(UsageRollupTenantState state, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(state);
        var document = new BsonDocument
        {
            { "_id", state.TenantId },
            { "TenantId", state.TenantId },
            { "LastPassAt", ToBson(state.LastPassAt) },
            { "LastVerificationAt", ToBson(state.LastVerificationAt) },
            { "RawPurgedBefore", state.RawPurgedBefore is { } purged ? purged.ToString(DayFormat, CultureInfo.InvariantCulture) : BsonNull.Value },
            { "UpdatedAt", new BsonDateTime(state.UpdatedAt.UtcDateTime) }
        };
        await _state.ReplaceOneAsync(
            Builders<BsonDocument>.Filter.Eq("_id", state.TenantId), document, new ReplaceOptions { IsUpsert = true }, cancellationToken);
    }

    private static string DocumentId(string tenantId, DateOnly day) => $"{tenantId}|{day.ToString(DayFormat, CultureInfo.InvariantCulture)}";

    private static string PartId(string dayId, string generation, int index) => $"{dayId}|{generation}|{index.ToString(CultureInfo.InvariantCulture)}";

    private static IEnumerable<string> PartIds(BsonDocument head)
        => Enumerable.Range(0, head["Parts"].ToInt32()).Select(index => PartId(head["_id"].AsString, head["Generation"].AsString, index));

    private static BsonValue ToBson(DateTimeOffset? instant) => instant is { } value ? new BsonDateTime(value.UtcDateTime) : BsonNull.Value;

    private static DateTimeOffset? ReadInstant(BsonDocument document, string name)
        => document.TryGetValue(name, out var value) && value.IsValidDateTime
            ? new DateTimeOffset(value.ToUniversalTime(), TimeSpan.Zero)
            : null;

    private static UsageRollupDayState ReadState(string tenantId, BsonDocument document)
        => new(
            tenantId,
            DateOnly.ParseExact(document["Day"].AsString, DayFormat, CultureInfo.InvariantCulture),
            document["SchemaVersion"].ToInt32(),
            document["LedgerRows"].ToInt64(),
            document["GenerationRows"].ToInt64(),
            ReadInstant(document, "RolledAt") ?? default,
            document.TryGetValue("Dirty", out var dirty) && dirty.IsBoolean && dirty.AsBoolean);

    private static BsonDocument ToDocument(UsageRollupRow row)
    {
        var m = row.Measures;
        return new BsonDocument
        {
            { "Kind", (int)row.Kind },
            { "UserId", row.UserId },
            { "AgentId", row.AgentId },
            { "AgentName", row.AgentName },
            { "Provider", row.Provider },
            { "Model", row.Model },
            { "Purpose", row.Purpose },
            { "Executor", row.Executor },
            { "Operation", row.Operation },
            { "Currency", row.Currency },
            { "Calls", m.Calls },
            { "Tokens", m.Tokens },
            { "InputTokens", m.InputTokens },
            { "OutputTokens", m.OutputTokens },
            { "CacheReadTokens", m.CacheReadTokens },
            { "CacheWriteTokens", m.CacheWriteTokens },
            { "CacheWrite1hTokens", m.CacheWrite1hTokens },
            { "ReasoningTokens", m.ReasoningTokens },
            { "Cost", new BsonDecimal128(m.Cost) },
            { "UnpricedCalls", m.UnpricedCalls },
            { "UnavailableCalls", m.UnavailableCalls },
            { "EstimatedCalls", m.EstimatedCalls },
            { "PartialCalls", m.PartialCalls },
            { "Sessions", m.Sessions },
            { "Units", new BsonDecimal128(m.Units) }
        };
    }

    private static UsageRollupRow ReadRow(string tenantId, DateOnly day, BsonDocument row)
        => new(
            tenantId, day, (UsageRollupKind)row["Kind"].ToInt32(),
            MongoUsagePipelines.ReadText(row, "UserId"), MongoUsagePipelines.ReadText(row, "AgentId"),
            MongoUsagePipelines.ReadText(row, "Provider"), MongoUsagePipelines.ReadText(row, "Model"),
            row["Purpose"].ToInt32(), MongoUsagePipelines.ReadText(row, "Executor"), MongoUsagePipelines.ReadText(row, "Operation"),
            MongoUsagePipelines.ReadText(row, "Currency"),
            new UsageMeasures(
                Calls: MongoUsagePipelines.ReadLong(row, "Calls"),
                Tokens: MongoUsagePipelines.ReadLong(row, "Tokens"),
                InputTokens: MongoUsagePipelines.ReadLong(row, "InputTokens"),
                OutputTokens: MongoUsagePipelines.ReadLong(row, "OutputTokens"),
                CacheReadTokens: MongoUsagePipelines.ReadLong(row, "CacheReadTokens"),
                CacheWriteTokens: MongoUsagePipelines.ReadLong(row, "CacheWriteTokens"),
                CacheWrite1hTokens: MongoUsagePipelines.ReadLong(row, "CacheWrite1hTokens"),
                ReasoningTokens: MongoUsagePipelines.ReadLong(row, "ReasoningTokens"),
                Cost: MongoUsagePipelines.ReadDecimal(row, "Cost"),
                UnpricedCalls: MongoUsagePipelines.ReadLong(row, "UnpricedCalls"),
                UnavailableCalls: MongoUsagePipelines.ReadLong(row, "UnavailableCalls"),
                EstimatedCalls: MongoUsagePipelines.ReadLong(row, "EstimatedCalls"),
                PartialCalls: MongoUsagePipelines.ReadLong(row, "PartialCalls"),
                Sessions: MongoUsagePipelines.ReadLong(row, "Sessions"),
                Units: MongoUsagePipelines.ReadDecimal(row, "Units")))
        {
            AgentName = MongoUsagePipelines.ReadText(row, "AgentName")
        };
}
