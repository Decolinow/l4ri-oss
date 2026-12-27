using System.Text.Json;
using Lari.AI.Core.Home.Domain;
using Lari.AI.Core.Home.Ports;
using Lari.AI.Persistence.MongoDB.Migrations;
using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Driver;

namespace Lari.AI.Persistence.MongoDB.Home;

/// <summary>
/// MongoDB-backed <see cref="IHomeAuditStore"/> over <c>home_audit_log</c>. Each record expires
/// <see cref="HomeOptions.AuditRetention"/>, or the days the tenant saved, after it happened, through a TTL index. Every read filters by tenant.
/// </summary>
public sealed class MongoHomeAuditStore(IMongoDatabase database, HomeOptions? options = null, IHomeLimitsStore? limits = null)
    : IHomeAuditStore, IMongoCollectionMigration
{
    private readonly IMongoCollection<Document> _entries = database.GetCollection<Document>("home_audit_log");
    private readonly TimeSpan _retention = (options ?? new HomeOptions()).AuditRetention;

    /// <summary>Creates the search index and the index that removes expired records.</summary>
    public async Task MigrateAsync(CancellationToken cancellationToken)
    {
        var keys = Builders<Document>.IndexKeys;
        await _entries.Indexes.CreateManyAsync(
            [
                new CreateIndexModel<Document>(
                    keys.Ascending(value => value.TenantId).Descending(value => value.AtTicks).Descending(value => value.Id),
                    new CreateIndexOptions { Name = "ix_home_audit_tenant_at" }),
                new CreateIndexModel<Document>(
                    keys.Ascending(value => value.ExpiresAt),
                    new CreateIndexOptions { Name = "ttl_home_audit", ExpireAfter = TimeSpan.Zero })
            ],
            cancellationToken);
    }

    /// <inheritdoc />
    public async ValueTask WriteAsync(HomeAuditEntry entry, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var days = limits is null ? null : (await limits.GetAsync(entry.Actor.TenantId, cancellationToken))?.AuditRetentionDays;
        var retention = days is { } saved ? TimeSpan.FromDays(saved) : _retention;
        await _entries.InsertOneAsync(
            new Document
            {
                Id = entry.Id.ToString("N"),
                TenantId = entry.Actor.TenantId,
                AtTicks = entry.At.UtcTicks,
                ExpiresAt = entry.At.UtcDateTime.Add(retention),
                UserId = entry.Actor.UserId,
                Profile = entry.Actor.Profile.ToString(),
                Channel = entry.Actor.Channel.ToString(),
                IsVoice = entry.Actor.IsVoice,
                VoiceRecognized = entry.Actor.VoiceRecognized,
                EntityId = entry.EntityId,
                Action = entry.Action,
                Risk = entry.Risk.ToString(),
                Result = entry.Result.ToString(),
                DataJson = JsonSerializer.Serialize(entry.Data),
                StateBefore = entry.StateBefore,
                StateAfter = entry.StateAfter,
                Detail = entry.Detail,
                DurationTicks = entry.Duration?.Ticks,
                ApprovalId = entry.ApprovalId
            },
            cancellationToken: cancellationToken);
    }

    /// <inheritdoc />
    public async ValueTask<HomeAuditPage> QueryAsync(string tenantId, HomeAuditFilter filter, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(filter);
        var builder = Builders<Document>.Filter;
        var query = builder.Eq(value => value.TenantId, tenantId);
        if (filter.UserId is not null) query &= builder.Eq(value => value.UserId, filter.UserId);
        if (filter.EntityId is not null) query &= builder.Eq(value => value.EntityId, filter.EntityId);
        if (filter.Channel is { } channel) query &= builder.Eq(value => value.Channel, channel.ToString());
        if (filter.From is { } from) query &= builder.Gte(value => value.AtTicks, from.UtcTicks);
        if (filter.Before is { } before) query &= builder.Lt(value => value.AtTicks, before.UtcTicks);
        if (HomeAuditCursor.Parse(filter.Cursor) is { } after)
        {
            query &= builder.Lt(value => value.AtTicks, after.Ticks)
                | (builder.Eq(value => value.AtTicks, after.Ticks) & builder.Lt(value => value.Id, after.Id));
        }

        var limit = Math.Clamp(filter.Limit, 1, HomeAuditCursor.MaxPageSize);
        var matches = await _entries.Find(query)
            .Sort(Builders<Document>.Sort.Descending(value => value.AtTicks).Descending(value => value.Id))
            .Limit(limit + 1)
            .ToListAsync(cancellationToken);

        string? next = null;
        if (matches.Count > limit)
        {
            matches.RemoveAt(limit);
            next = new HomeAuditCursor(matches[^1].AtTicks, matches[^1].Id).ToString();
        }

        return new HomeAuditPage([.. matches.Select(value => value.ToDomain())], next);
    }

    /// <inheritdoc />
    public async ValueTask<long> PurgeBeforeAsync(string tenantId, DateTimeOffset before, CancellationToken cancellationToken = default)
    {
        var ticks = before.UtcTicks;
        return (await _entries.DeleteManyAsync(value => value.TenantId == tenantId && value.AtTicks < ticks, cancellationToken)).DeletedCount;
    }

    private sealed class Document
    {
        [BsonId]
        public string Id { get; set; } = string.Empty;

        public string TenantId { get; set; } = string.Empty;

        public long AtTicks { get; set; }

        public DateTime ExpiresAt { get; set; }

        public string? UserId { get; set; }

        public string Profile { get; set; } = string.Empty;

        public string Channel { get; set; } = string.Empty;

        public bool IsVoice { get; set; }

        public bool VoiceRecognized { get; set; }

        public string EntityId { get; set; } = string.Empty;

        public string Action { get; set; } = string.Empty;

        public string Risk { get; set; } = string.Empty;

        public string Result { get; set; } = string.Empty;

        public string DataJson { get; set; } = "{}";

        public string? StateBefore { get; set; }

        public string? StateAfter { get; set; }

        public string? Detail { get; set; }

        public long? DurationTicks { get; set; }

        public string? ApprovalId { get; set; }

        public HomeAuditEntry ToDomain()
        {
            var channel = Enum.Parse<HomeChannel>(Channel);
            var actor = UserId is null
                ? HomeActor.ForUnrecognizedVoice(TenantId, channel)
                : HomeActor.ForUser(TenantId, UserId, Enum.Parse<HomeProfile>(Profile), channel, IsVoice, VoiceRecognized);
            return new HomeAuditEntry(
                Guid.ParseExact(Id, "N"),
                new DateTimeOffset(AtTicks, TimeSpan.Zero),
                actor,
                EntityId,
                Action,
                Enum.Parse<HomeRiskClass>(Risk),
                Enum.Parse<HomeAuditResult>(Result))
            {
                Data = JsonSerializer.Deserialize<Dictionary<string, object?>>(DataJson) ?? [],
                StateBefore = StateBefore,
                StateAfter = StateAfter,
                Detail = Detail,
                Duration = DurationTicks is { } duration ? TimeSpan.FromTicks(duration) : null,
                ApprovalId = ApprovalId
            };
        }
    }
}
