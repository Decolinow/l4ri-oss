using Lari.AI.Core.Voice.Domain;
using Lari.AI.Core.Voice.Ports;
using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Driver;

namespace Lari.AI.Persistence.MongoDB.Voice;

/// <summary>
/// MongoDB-backed <see cref="IVoiceSettingsStore"/>: <c>voice_preferences</c> with one document per user,
/// <c>voice_limits</c> and <c>voice_engines</c> with one per tenant.
/// </summary>
public sealed class MongoVoiceSettingsStore(IMongoDatabase database) : IVoiceSettingsStore
{
    private readonly IMongoCollection<Document<VoicePreferences>> _preferences =
        database.GetCollection<Document<VoicePreferences>>("voice_preferences");

    private readonly IMongoCollection<Document<VoiceLimitsOptions>> _limits =
        database.GetCollection<Document<VoiceLimitsOptions>>("voice_limits");

    private readonly IMongoCollection<Document<VoiceEngineOptions>> _engines =
        database.GetCollection<Document<VoiceEngineOptions>>("voice_engines");

    /// <inheritdoc />
    public Task<VoicePreferences?> GetPreferencesAsync(string tenantId, string userId, CancellationToken cancellationToken = default)
        => GetAsync(_preferences, UserKey(tenantId, userId), cancellationToken);

    /// <inheritdoc />
    public Task SavePreferencesAsync(string tenantId, string userId, VoicePreferences preferences, CancellationToken cancellationToken = default)
        => SaveAsync(_preferences, UserKey(tenantId, userId), preferences, cancellationToken);

    /// <inheritdoc />
    public Task<VoiceLimitsOptions?> GetLimitsAsync(string tenantId, CancellationToken cancellationToken = default)
        => GetAsync(_limits, tenantId, cancellationToken);

    /// <inheritdoc />
    public Task SaveLimitsAsync(string tenantId, VoiceLimitsOptions limits, CancellationToken cancellationToken = default)
        => SaveAsync(_limits, tenantId, limits, cancellationToken);

    /// <inheritdoc />
    public Task<VoiceEngineOptions?> GetEnginesAsync(string tenantId, CancellationToken cancellationToken = default)
        => GetAsync(_engines, tenantId, cancellationToken);

    /// <inheritdoc />
    public Task SaveEnginesAsync(string tenantId, VoiceEngineOptions engines, CancellationToken cancellationToken = default)
        => SaveAsync(_engines, tenantId, engines, cancellationToken);

    // The separator cannot be typed, so two pairs never share a key.
    private static string UserKey(string tenantId, string userId) => $"{tenantId}\u001f{userId}";

    private static async Task<T?> GetAsync<T>(IMongoCollection<Document<T>> collection, string id, CancellationToken cancellationToken)
        where T : class
        => (await collection.Find(document => document.Id == id).FirstOrDefaultAsync(cancellationToken))?.Value;

    private static async Task SaveAsync<T>(IMongoCollection<Document<T>> collection, string id, T value, CancellationToken cancellationToken)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(value);
        await collection.ReplaceOneAsync(
            document => document.Id == id,
            new Document<T> { Id = id, Value = value },
            new ReplaceOptions { IsUpsert = true },
            cancellationToken);
    }

    private sealed class Document<T>
        where T : class
    {
        [BsonId]
        public string Id { get; set; } = string.Empty;

        public T Value { get; set; } = null!;
    }
}
