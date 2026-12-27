using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Persistence.MongoDB.Migrations;
using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Driver;

namespace Lari.AI.Persistence.MongoDB.Tools;

/// <summary>MongoDB-backed <see cref="IProblemReportStore"/>: one document per group in <c>problem_reports</c>. Every read filters by tenant.</summary>
public sealed class MongoProblemReportStore : IProblemReportStore, IMongoCollectionMigration
{
    private readonly IMongoCollection<Document> _reports;

    /// <summary>Binds the store to the <c>problem_reports</c> collection of <paramref name="database"/>.</summary>
    /// <param name="database">The Mongo database that owns the collection.</param>
    public MongoProblemReportStore(IMongoDatabase database)
    {
        _reports = database.GetCollection<Document>("problem_reports");
    }

    /// <inheritdoc/>
    /// <remarks>Creates a non-unique index on (tenant id, last time descending).</remarks>
    public async Task MigrateAsync(CancellationToken cancellationToken)
    {
        await _reports.Indexes.CreateOneAsync(
            new CreateIndexModel<Document>(Builders<Document>.IndexKeys.Ascending(value => value.TenantId).Descending(value => value.LastSeenAt)),
            cancellationToken: cancellationToken);
    }

    /// <inheritdoc/>
    /// <remarks>One upsert whose id is the group, so concurrent reports of a group add up.</remarks>
    public async ValueTask RecordAsync(ProblemReport report, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(report);
        // The tenant id goes last: it is the only part that may hold the separator.
        var id = $"{report.AgentId.Value}|{report.Category}|{report.ToolName}|{report.GroupKey}|{report.TenantId}";
        var update = Builders<Document>.Update
            .SetOnInsert(value => value.TenantId, report.TenantId)
            .SetOnInsert(value => value.AgentId, report.AgentId.Value)
            .SetOnInsert(value => value.Category, report.Category)
            .SetOnInsert(value => value.ToolName, report.ToolName)
            .SetOnInsert(value => value.Summary, report.Summary)
            .SetOnInsert(value => value.GroupKey, report.GroupKey)
            .SetOnInsert(value => value.FirstSeenAt, report.FirstSeenAt.UtcDateTime)
            .Set(value => value.LastSeenAt, report.LastSeenAt.UtcDateTime)
            .Set(value => value.LastRunId, report.LastRunId.Value)
            .Inc(value => value.Count, report.Count);
        try
        {
            await UpsertAsync();
        }
        catch (MongoWriteException ex) when (ex.WriteError?.Category == ServerErrorCategory.DuplicateKey)
        {
            // Another replica inserted the group first; this one now updates it.
            await UpsertAsync();
        }

        Task UpsertAsync() => _reports.UpdateOneAsync(value => value.Id == id, update, new UpdateOptions { IsUpsert = true }, cancellationToken);
    }

    /// <inheritdoc/>
    public async ValueTask<IReadOnlyList<ProblemReport>> ListAsync(string tenantId, int limit, CancellationToken cancellationToken = default)
    {
        var documents = await _reports.Find(value => value.TenantId == tenantId)
            .SortByDescending(value => value.LastSeenAt)
            .Limit(Math.Max(1, limit))
            .ToListAsync(cancellationToken);
        return [.. documents.Select(value => new ProblemReport(
            value.TenantId, new AgentId(value.AgentId), value.Category, value.ToolName, value.Summary, value.GroupKey, value.Count,
            new DateTimeOffset(value.FirstSeenAt, TimeSpan.Zero), new DateTimeOffset(value.LastSeenAt, TimeSpan.Zero), new AgentRunId(value.LastRunId)))];
    }

    private sealed class Document
    {
        [BsonId] public string Id { get; set; } = string.Empty;
        public string TenantId { get; set; } = string.Empty;
        public Guid AgentId { get; set; }
        public string Category { get; set; } = string.Empty;
        public string? ToolName { get; set; }
        public string Summary { get; set; } = string.Empty;
        public string GroupKey { get; set; } = string.Empty;
        public long Count { get; set; }
        [BsonDateTimeOptions(Kind = DateTimeKind.Utc)] public DateTime FirstSeenAt { get; set; }
        [BsonDateTimeOptions(Kind = DateTimeKind.Utc)] public DateTime LastSeenAt { get; set; }
        public Guid LastRunId { get; set; }
    }
}
