using System.Globalization;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Persistence.MongoDB.Migrations;
using MongoDB.Bson;
using MongoDB.Driver;

namespace Lari.AI.Persistence.MongoDB.Billing;

/// <summary>
/// Durable <see cref="IUsageExportStateStore"/> in MongoDB: one document per tenant, day and dataset in <c>lari_usage_export_days</c>
/// (<c>_id = "tenant|yyyy-MM-dd|dataset"</c>, unique index <c>ux_tenant_day_dataset</c>; the day is stored as <c>yyyy-MM-dd</c> text, which sorts
/// and ranges like the date), and one status document per tenant in <c>lari_usage_export_status</c> (unique index <c>ux_tenant</c>).
/// </summary>
public sealed class MongoUsageExportStateStore : IUsageExportStateStore, IMongoCollectionMigration
{
    private const string DaysCollection = "lari_usage_export_days";
    private const string StatusCollection = "lari_usage_export_status";
    private const string DayFormat = "yyyy-MM-dd";

    private readonly IMongoCollection<BsonDocument> _days;
    private readonly IMongoCollection<BsonDocument> _status;

    /// <summary>Binds the store to the <c>lari_usage_export_days</c> and <c>lari_usage_export_status</c> collections of <paramref name="database"/>.</summary>
    /// <param name="database">The Mongo database that owns the collections.</param>
    public MongoUsageExportStateStore(IMongoDatabase database)
    {
        _days = database.GetCollection<BsonDocument>(DaysCollection);
        _status = database.GetCollection<BsonDocument>(StatusCollection);
    }

    /// <inheritdoc/>
    /// <remarks>Creates the unique indexes <c>ux_tenant_day_dataset</c> on the day collection and <c>ux_tenant</c> on the status collection.</remarks>
    public async Task MigrateAsync(CancellationToken cancellationToken)
    {
        await _days.Indexes.CreateOneAsync(
            new CreateIndexModel<BsonDocument>(
                Builders<BsonDocument>.IndexKeys.Ascending("TenantId").Ascending("Day").Ascending("Dataset"),
                new CreateIndexOptions { Name = "ux_tenant_day_dataset", Unique = true }),
            cancellationToken: cancellationToken);
        await _status.Indexes.CreateOneAsync(
            new CreateIndexModel<BsonDocument>(
                Builders<BsonDocument>.IndexKeys.Ascending("TenantId"),
                new CreateIndexOptions { Name = "ux_tenant", Unique = true }),
            cancellationToken: cancellationToken);
    }

    /// <inheritdoc/>
    /// <remarks>Day states of the tenant between the two dates (both inclusive), ordered by day then dataset.</remarks>
    public async ValueTask<IReadOnlyList<UsageExportDayState>> ListDaysAsync(
        string tenantId, DateOnly from, DateOnly toInclusive, CancellationToken cancellationToken = default)
    {
        var builder = Builders<BsonDocument>.Filter;
        var filter = builder.Eq("TenantId", tenantId)
            & builder.Gte("Day", Text(from))
            & builder.Lte("Day", Text(toInclusive));
        var documents = await _days.Find(filter)
            .Sort(Builders<BsonDocument>.Sort.Ascending("Day").Ascending("Dataset"))
            .ToListAsync(cancellationToken);
        return documents.Select(document => ReadDay(tenantId, document)).ToArray();
    }

    /// <inheritdoc/>
    /// <remarks>Replaces the document for the (tenant, day, dataset) key, inserting it when absent.</remarks>
    public async ValueTask SaveDayAsync(UsageExportDayState state, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(state);
        var document = new BsonDocument
        {
            { "_id", DocumentId(state.TenantId, state.Day, state.Dataset) },
            { "TenantId", state.TenantId },
            { "Day", Text(state.Day) },
            { "Dataset", (int)state.Dataset },
            { "Rows", state.Rows },
            { "Parts", state.Parts },
            { "ManifestVersion", state.ManifestVersion },
            { "ExportedAt", new BsonDateTime(state.ExportedAt.UtcDateTime) },
            { "SourceRolledAt", state.SourceRolledAt is { } rolled ? new BsonDateTime(rolled.UtcDateTime) : BsonNull.Value },
            { "SchemaVersion", state.SchemaVersion }
        };
        await _days.ReplaceOneAsync(
            Builders<BsonDocument>.Filter.Eq("_id", document["_id"]), document, new ReplaceOptions { IsUpsert = true }, cancellationToken);
    }

    /// <inheritdoc/>
    /// <remarks>Deletes the day states of the tenant for the given days across all datasets; does nothing when <paramref name="days"/> is empty.</remarks>
    public async ValueTask InvalidateDaysAsync(string tenantId, IReadOnlyCollection<DateOnly> days, CancellationToken cancellationToken = default)
    {
        if (days.Count == 0) return;
        var names = days.Distinct().Select(Text).ToArray();
        await _days.DeleteManyAsync(
            Builders<BsonDocument>.Filter.Eq("TenantId", tenantId) & Builders<BsonDocument>.Filter.In("Day", names),
            cancellationToken);
    }

    /// <inheritdoc/>
    /// <remarks>Returns an empty status (no runs, zero counters) when the tenant has no status document.</remarks>
    public async ValueTask<UsageExportStatus> GetStatusAsync(string tenantId, CancellationToken cancellationToken = default)
    {
        var document = await _status.Find(Builders<BsonDocument>.Filter.Eq("TenantId", tenantId)).FirstOrDefaultAsync(cancellationToken);
        if (document is null) return new UsageExportStatus(tenantId, null, null, null, 0, 0);
        return new UsageExportStatus(
            tenantId,
            ReadInstant(document, "LastRunAt"),
            ReadInstant(document, "LastSuccessAt"),
            document.TryGetValue("LastError", out var error) && error.IsString ? error.AsString : null,
            document.TryGetValue("FilesWritten", out var files) && files.IsNumeric ? files.ToInt64() : 0,
            document.TryGetValue("RowsWritten", out var rows) && rows.IsNumeric ? rows.ToInt64() : 0);
    }

    /// <inheritdoc/>
    /// <remarks>Replaces the tenant's single status document, inserting it when absent.</remarks>
    public async ValueTask SaveStatusAsync(UsageExportStatus status, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(status);
        var document = new BsonDocument
        {
            { "_id", status.TenantId },
            { "TenantId", status.TenantId },
            { "LastRunAt", ToBson(status.LastRunAt) },
            { "LastSuccessAt", ToBson(status.LastSuccessAt) },
            { "LastError", status.LastError is { } error ? new BsonString(error) : BsonNull.Value },
            { "FilesWritten", status.FilesWritten },
            { "RowsWritten", status.RowsWritten }
        };
        await _status.ReplaceOneAsync(
            Builders<BsonDocument>.Filter.Eq("_id", status.TenantId), document, new ReplaceOptions { IsUpsert = true }, cancellationToken);
    }

    private static string Text(DateOnly day) => day.ToString(DayFormat, CultureInfo.InvariantCulture);

    private static string DocumentId(string tenantId, DateOnly day, UsageExportDataset dataset)
        => $"{tenantId}|{Text(day)}|{(int)dataset}";

    private static BsonValue ToBson(DateTimeOffset? instant) => instant is { } value ? new BsonDateTime(value.UtcDateTime) : BsonNull.Value;

    private static DateTimeOffset? ReadInstant(BsonDocument document, string name)
        => document.TryGetValue(name, out var value) && value.IsValidDateTime
            ? new DateTimeOffset(value.ToUniversalTime(), TimeSpan.Zero)
            : null;

    private static UsageExportDayState ReadDay(string tenantId, BsonDocument document)
        => new(
            tenantId,
            DateOnly.ParseExact(document["Day"].AsString, DayFormat, CultureInfo.InvariantCulture),
            (UsageExportDataset)document["Dataset"].ToInt32(),
            document["Rows"].ToInt64(),
            document["Parts"].ToInt32(),
            document["ManifestVersion"].ToInt32(),
            ReadInstant(document, "ExportedAt") ?? default,
            ReadInstant(document, "SourceRolledAt"),
            document["SchemaVersion"].ToInt32());
}
