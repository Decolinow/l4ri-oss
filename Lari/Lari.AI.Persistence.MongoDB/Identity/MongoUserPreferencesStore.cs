using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Persistence.MongoDB.Migrations;
using MongoDB.Driver;

namespace Lari.AI.Persistence.MongoDB.Identity;

/// <summary>
/// Per-user display preferences (collection <c>user_preferences</c>, unique on tenant and user). The document is stored as a
/// plain string map; the keys are whitelisted by <see cref="UserPreferencesPolicy"/> before they reach the store.
/// </summary>
public sealed class MongoUserPreferencesStore : IUserPreferencesStore, IMongoCollectionMigration
{
    private readonly IMongoCollection<UserPreferencesDocument> _documents;

    /// <summary>Binds the store to the <c>user_preferences</c> collection of <paramref name="database"/>.</summary>
    /// <param name="database">The Mongo database that owns the collection.</param>
    public MongoUserPreferencesStore(IMongoDatabase database)
    {
        _documents = database.GetCollection<UserPreferencesDocument>("user_preferences");
    }

    /// <inheritdoc/>
    /// <remarks>Creates a unique index on (tenant, user).</remarks>
    public async Task MigrateAsync(CancellationToken cancellationToken)
    {
        await _documents.Indexes.CreateOneAsync(
            new CreateIndexModel<UserPreferencesDocument>(
                Builders<UserPreferencesDocument>.IndexKeys.Ascending(value => value.TenantId).Ascending(value => value.UserId),
                new CreateIndexOptions { Unique = true }),
            cancellationToken: cancellationToken);
    }

    /// <inheritdoc/>
    /// <remarks>Tenant and user ids are trimmed and lower-cased; throws <see cref="ArgumentException"/> when either is blank.</remarks>
    public async ValueTask<UserPreferences?> GetAsync(string tenantId, string userId, CancellationToken cancellationToken = default)
    {
        var tenant = NormalizePart(tenantId, nameof(tenantId));
        var user = NormalizePart(userId, nameof(userId));
        var document = await _documents.Find(value => value.TenantId == tenant && value.UserId == user).FirstOrDefaultAsync(cancellationToken);
        return document?.ToDomain();
    }

    /// <inheritdoc/>
    /// <remarks>Replaces the (normalized tenant, user) document, inserting it when absent; the values are copied into an ordinal string map. Returns the stored preferences.</remarks>
    public async ValueTask<UserPreferences> UpsertAsync(UserPreferences preferences, CancellationToken cancellationToken = default)
    {
        var document = new UserPreferencesDocument
        {
            TenantId = NormalizePart(preferences.TenantId, nameof(preferences.TenantId)),
            UserId = NormalizePart(preferences.UserId, nameof(preferences.UserId)),
            Values = new Dictionary<string, string>(preferences.Values ?? new Dictionary<string, string>(), StringComparer.Ordinal),
            UpdatedAt = preferences.UpdatedAt
        };
        await _documents.ReplaceOneAsync(
            value => value.TenantId == document.TenantId && value.UserId == document.UserId,
            document,
            new ReplaceOptions { IsUpsert = true },
            cancellationToken);
        return document.ToDomain();
    }

    private static string NormalizePart(string value, string parameterName)
        => string.IsNullOrWhiteSpace(value) ? throw new ArgumentException("Value is required.", parameterName) : value.Trim().ToLowerInvariant();

    private sealed class UserPreferencesDocument
    {
        public string TenantId { get; set; } = string.Empty;

        public string UserId { get; set; } = string.Empty;

        public Dictionary<string, string> Values { get; set; } = new();

        public DateTimeOffset UpdatedAt { get; set; }

        public UserPreferences ToDomain() => new(TenantId, UserId, Values, UpdatedAt);
    }
}
