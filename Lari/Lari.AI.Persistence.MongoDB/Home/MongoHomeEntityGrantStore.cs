using Lari.AI.Core.Home.Domain;
using Lari.AI.Core.Home.Ports;
using Lari.AI.Persistence.MongoDB.Migrations;
using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Driver;

namespace Lari.AI.Persistence.MongoDB.Home;

/// <summary>
/// MongoDB-backed <see cref="IHomeEntityGrantStore"/> over <c>home_grants</c>, one document per tenant and subject, and
/// <c>home_entity_settings</c>, one per tenant and entity.
/// </summary>
public sealed class MongoHomeEntityGrantStore(IMongoDatabase database) : IHomeEntityGrantStore, IMongoCollectionMigration
{
    private readonly IMongoCollection<GrantDocument> _grants = database.GetCollection<GrantDocument>("home_grants");
    private readonly IMongoCollection<SettingsDocument> _settings = database.GetCollection<SettingsDocument>("home_entity_settings");

    /// <summary>Creates the index that lists the settings of a tenant.</summary>
    public async Task MigrateAsync(CancellationToken cancellationToken)
        => await _settings.Indexes.CreateOneAsync(
            new CreateIndexModel<SettingsDocument>(
                Builders<SettingsDocument>.IndexKeys.Ascending(value => value.Id.TenantId),
                new CreateIndexOptions { Name = "ix_home_entity_settings_tenant" }),
            cancellationToken: cancellationToken);

    /// <inheritdoc />
    public async ValueTask<IReadOnlySet<string>> GetGrantsAsync(string tenantId, HomeGrantSubject subject, CancellationToken cancellationToken = default)
    {
        var id = GrantId(tenantId, subject);
        var document = await _grants.Find(value => value.Id == id).FirstOrDefaultAsync(cancellationToken);
        return new HashSet<string>(document?.EntityIds ?? [], StringComparer.Ordinal);
    }

    /// <inheritdoc />
    public async ValueTask SetGrantsAsync(string tenantId, HomeGrantSubject subject, IReadOnlyCollection<string> entityIds, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entityIds);
        var id = GrantId(tenantId, subject);
        await _grants.ReplaceOneAsync(
            value => value.Id == id,
            new GrantDocument { Id = id, EntityIds = [.. entityIds.Distinct(StringComparer.Ordinal)] },
            new ReplaceOptions { IsUpsert = true },
            cancellationToken);
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<HomeEntitySettings>> ListSettingsAsync(string tenantId, CancellationToken cancellationToken = default)
        => [.. (await _settings.Find(value => value.Id.TenantId == tenantId).ToListAsync(cancellationToken))
            .OrderBy(value => value.Id.Key, StringComparer.Ordinal)
            .Select(value => new HomeEntitySettings(value.Id.Key)
            {
                RaisedRisk = value.RaisedRisk is { } risk ? Enum.Parse<HomeRiskClass>(risk) : null,
                ReviewedAt = value.ReviewedAt is { } reviewed ? new DateTimeOffset(DateTime.SpecifyKind(reviewed, DateTimeKind.Utc)) : null
            })];

    /// <inheritdoc />
    public async ValueTask UpsertSettingsAsync(string tenantId, HomeEntitySettings settings, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var id = new TenantKey { TenantId = tenantId, Key = settings.EntityId };
        await _settings.ReplaceOneAsync(
            value => value.Id == id,
            new SettingsDocument { Id = id, RaisedRisk = settings.RaisedRisk?.ToString(), ReviewedAt = settings.ReviewedAt?.UtcDateTime },
            new ReplaceOptions { IsUpsert = true },
            cancellationToken);
    }

    private static TenantKey GrantId(string tenantId, HomeGrantSubject subject)
    {
        ArgumentNullException.ThrowIfNull(subject);
        return new TenantKey { TenantId = tenantId, Key = subject.UserId is { } user ? "user:" + user : "profile:" + subject.Profile };
    }

    private sealed class TenantKey
    {
        public string TenantId { get; set; } = string.Empty;

        public string Key { get; set; } = string.Empty;
    }

    private sealed class GrantDocument
    {
        [BsonId]
        public TenantKey Id { get; set; } = new();

        public List<string> EntityIds { get; set; } = [];
    }

    private sealed class SettingsDocument
    {
        [BsonId]
        public TenantKey Id { get; set; } = new();

        public string? RaisedRisk { get; set; }

        public DateTime? ReviewedAt { get; set; }
    }
}
