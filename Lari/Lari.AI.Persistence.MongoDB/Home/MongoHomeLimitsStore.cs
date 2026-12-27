using Lari.AI.Core.Home.Domain;
using Lari.AI.Core.Home.Ports;
using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Driver;

namespace Lari.AI.Persistence.MongoDB.Home;

/// <summary>MongoDB-backed <see cref="IHomeLimitsStore"/> over <c>home_limits</c>, one document per tenant.</summary>
public sealed class MongoHomeLimitsStore(IMongoDatabase database) : IHomeLimitsStore
{
    private readonly IMongoCollection<Document> _limits = database.GetCollection<Document>("home_limits");

    /// <inheritdoc />
    public async ValueTask<HomeLimits?> GetAsync(string tenantId, CancellationToken cancellationToken = default)
    {
        var document = await _limits.Find(value => value.TenantId == tenantId).FirstOrDefaultAsync(cancellationToken);
        return document is null ? null : new HomeLimits
        {
            ActionsPerUserPerMinute = document.ActionsPerUserPerMinute,
            MinEntityActionInterval = TimeSpan.FromTicks(document.MinEntityActionIntervalTicks),
            ApprovalRequestsPerUserPerHour = document.ApprovalRequestsPerUserPerHour,
            LoopThreshold = document.LoopThreshold,
            MaxListedEntities = document.MaxListedEntities,
            AuditRetentionDays = document.AuditRetentionDays,
            NameMaxLength = document.NameMaxLength
        };
    }

    /// <inheritdoc />
    public async ValueTask UpsertAsync(string tenantId, HomeLimits limits, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(limits);
        await _limits.ReplaceOneAsync(
            value => value.TenantId == tenantId,
            new Document
            {
                TenantId = tenantId,
                ActionsPerUserPerMinute = limits.ActionsPerUserPerMinute,
                MinEntityActionIntervalTicks = limits.MinEntityActionInterval.Ticks,
                ApprovalRequestsPerUserPerHour = limits.ApprovalRequestsPerUserPerHour,
                LoopThreshold = limits.LoopThreshold,
                MaxListedEntities = limits.MaxListedEntities,
                AuditRetentionDays = limits.AuditRetentionDays,
                NameMaxLength = limits.NameMaxLength
            },
            new ReplaceOptions { IsUpsert = true },
            cancellationToken);
    }

    private sealed class Document
    {
        [BsonId]
        public string TenantId { get; set; } = string.Empty;

        public int ActionsPerUserPerMinute { get; set; }

        public long MinEntityActionIntervalTicks { get; set; }

        public int ApprovalRequestsPerUserPerHour { get; set; }

        public int LoopThreshold { get; set; }

        public int MaxListedEntities { get; set; }

        public int? AuditRetentionDays { get; set; }

        public int? NameMaxLength { get; set; }
    }
}
