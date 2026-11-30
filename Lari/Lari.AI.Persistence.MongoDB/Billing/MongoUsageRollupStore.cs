using System.Globalization;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Persistence.MongoDB.Migrations;
using MongoDB.Bson;
using MongoDB.Driver;

namespace Lari.AI.Persistence.MongoDB.Billing;

/// <summary>
/// Durable <see cref="IUsageRollupStore"/> in MongoDB: <b>one document per tenant and day</b> (<c>_id = "tenant|yyyy-MM-dd"</c>) holding
/// all the rows of the day, so a replace is one atomic document write on a standalone server and a reader never sees half a day
/// (the deployment has no replica set, so no multi-document transaction is available or needed). A day with more than
/// <see cref="MaxRowsPerDay"/> rows is refused, which keeps the 16 MB document limit far away.
/// </summary>
public sealed class MongoUsageRollupStore : IUsageRollupStore, IMongoCollectionMigration
{
    /// <summary>The most rows one day document may hold (about 8 MB), far beyond any realistic cardinality.</summary>
    public const int MaxRowsPerDay = 40_000;

    private const string DaysCollection = "lari_usage_rollups";
    private const string StateCollection = "lari_usage_rollup_state";
    private const string DayFormat = "yyyy-MM-dd";

    private readonly IMongoCollection<BsonDocument> _days;
    private readonly IMongoCollection<BsonDocument> _state;

    /// <summary>Binds the store to the <c>lari_usage_rollups</c> (one document per tenant and day) and <c>lari_usage_rollup_state</c> (one per tenant) collections of <paramref name="database"/>.</summary>
    /// <param name="database">The Mongo database that owns the collections.</param>
    public MongoUsageRollupStore(IMongoDatabase database)
    {
        _days = database.GetCollection<BsonDocument>(DaysCollection);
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
    /// <remarks>Replaces the whole day document in one operation and clears its dirty flag. Throws <see cref="InvalidOperationException"/> when the day has more than <see cref="MaxRowsPerDay"/> rows.</remarks>
    public async ValueTask ReplaceDayAsync(UsageRollupDay day, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(day);
        if (day.Rows.Count > MaxRowsPerDay)
        {
            throw new InvalidOperationException(
                $"The rollup of {day.TenantId} on {day.Day.ToString(DayFormat, CultureInfo.InvariantCulture)} has {day.Rows.Count} rows, above the limit of {MaxRowsPerDay}.");
        }

        var document = new BsonDocument
        {
            { "_id", DocumentId(day.TenantId, day.Day) },
            { "TenantId", day.TenantId },
            { "Day", day.Day.ToString(DayFormat, CultureInfo.InvariantCulture) },
            { "SchemaVersion", day.SchemaVersion },
            { "LedgerRows", day.LedgerRows },
            { "GenerationRows", day.GenerationRows },
            { "RolledAt", new BsonDateTime(day.RolledAt.UtcDateTime) },
            { "Dirty", false },
            { "Rows", new BsonArray(day.Rows.Select(ToDocument)) }
        };
        // One document replaced in one operation: a reader sees the old document or the new one.
        await _days.ReplaceOneAsync(
            Builders<BsonDocument>.Filter.Eq("_id", document["_id"]),
            document,
            new ReplaceOptions { IsUpsert = true },
            cancellationToken);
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
        var documents = await _days.Find(Builders<BsonDocument>.Filter.In("_id", ids))
            .Project(Builders<BsonDocument>.Projection.Include("Day").Include("Rows"))
            .Sort(Builders<BsonDocument>.Sort.Ascending("Day"))
            .ToListAsync(cancellationToken);
        var rows = new List<UsageRollupRow>();
        foreach (var document in documents)
        {
            var day = DateOnly.ParseExact(document["Day"].AsString, DayFormat, CultureInfo.InvariantCulture);
            rows.AddRange(document["Rows"].AsBsonArray.Select(item => ReadRow(tenantId, day, item.AsBsonDocument)));
        }

        return rows;
    }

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
