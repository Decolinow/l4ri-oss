using System.Globalization;
using System.Text.RegularExpressions;
using Lari.AI.Core.Voice.Ports;
using Lari.AI.Persistence.MongoDB.Migrations;
using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Driver;

namespace Lari.AI.Persistence.MongoDB.Voice;

/// <summary>MongoDB-backed <see cref="IVoiceActivityStore"/> over <c>voice_consents</c> and <c>voice_daily_usage</c>.</summary>
public sealed class MongoVoiceActivityStore(IMongoDatabase database) : IVoiceActivityStore, IMongoCollectionMigration
{
    private readonly IMongoCollection<ConsentDocument> _consents = database.GetCollection<ConsentDocument>("voice_consents");
    private readonly IMongoCollection<UsageDocument> _usage = database.GetCollection<UsageDocument>("voice_daily_usage");

    /// <summary>Creates the index that removes the counters of past days.</summary>
    public async Task MigrateAsync(CancellationToken cancellationToken)
        => await _usage.Indexes.CreateOneAsync(
            new CreateIndexModel<UsageDocument>(
                Builders<UsageDocument>.IndexKeys.Ascending(document => document.ExpiresAt),
                new CreateIndexOptions { Name = "ttl_voice_daily_usage", ExpireAfter = TimeSpan.Zero }),
            cancellationToken: cancellationToken);

    /// <inheritdoc />
    public async Task<VoiceConsent?> GetConsentAsync(string tenantId, string userId, CancellationToken cancellationToken = default)
    {
        var id = UserKey(tenantId, userId);
        return await _consents.Find(document => document.Id == id).FirstOrDefaultAsync(cancellationToken) is { } found
            ? new VoiceConsent(found.Version, new DateTimeOffset(found.AcceptedAtTicks, TimeSpan.Zero))
            : null;
    }

    /// <inheritdoc />
    public async Task SaveConsentAsync(string tenantId, string userId, VoiceConsent consent, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(consent);
        var id = UserKey(tenantId, userId);
        await _consents.ReplaceOneAsync(
            document => document.Id == id,
            new ConsentDocument { Id = id, Version = consent.Version, AcceptedAtTicks = consent.AcceptedAt.UtcTicks },
            new ReplaceOptions { IsUpsert = true },
            cancellationToken);
    }

    /// <inheritdoc />
    public async Task<long> GetSecondsAsync(string tenantId, string userId, DateOnly day, CancellationToken cancellationToken = default)
    {
        var id = DayKey(tenantId, userId, day);
        return (await _usage.Find(document => document.Id == id).FirstOrDefaultAsync(cancellationToken))?.Seconds ?? 0;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<string, long>> ListSecondsAsync(string tenantId, DateOnly day, CancellationToken cancellationToken = default)
    {
        // The id is tenant, user and day: the tenant is an anchored prefix, so the primary index serves it.
        var prefix = $"{tenantId}\u001f";
        var suffix = $"\u001f{day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}";
        var found = await _usage.Find(Builders<UsageDocument>.Filter.Regex(
                document => document.Id, new global::MongoDB.Bson.BsonRegularExpression("^" + Regex.Escape(prefix))))
            .ToListAsync(cancellationToken);
        return found
            .Where(document => document.Seconds > 0 && document.Id.EndsWith(suffix, StringComparison.Ordinal))
            .ToDictionary(document => document.Id[prefix.Length..^suffix.Length], document => document.Seconds, StringComparer.Ordinal);
    }

    /// <inheritdoc />
    public async Task<bool> TryAddSecondsAsync(string tenantId, string userId, DateOnly day, long seconds, long limitSeconds, CancellationToken cancellationToken = default)
    {
        if (seconds > limitSeconds)
        {
            return false;
        }

        var id = DayKey(tenantId, userId, day);
        var room = limitSeconds - seconds;
        var update = Builders<UsageDocument>.Update
            .Inc(document => document.Seconds, seconds)
            .SetOnInsert(document => document.ExpiresAt, day.AddDays(2).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc));

        // A full day does not match the filter, so the upsert collides with the existing id. So does losing the race to create
        // the day, which the second attempt settles.
        for (var attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                await _usage.UpdateOneAsync(
                    document => document.Id == id && document.Seconds <= room,
                    update,
                    new UpdateOptions { IsUpsert = true },
                    cancellationToken);
                return true;
            }
            catch (MongoWriteException exception) when (exception.WriteError?.Category == ServerErrorCategory.DuplicateKey)
            {
            }
        }

        return false;
    }

    /// <inheritdoc />
    public async Task RemoveSecondsAsync(string tenantId, string userId, DateOnly day, long seconds, CancellationToken cancellationToken = default)
    {
        var id = DayKey(tenantId, userId, day);
        await _usage.UpdateOneAsync(
            document => document.Id == id && document.Seconds >= seconds,
            Builders<UsageDocument>.Update.Inc(document => document.Seconds, -seconds),
            cancellationToken: cancellationToken);
    }

    private static string UserKey(string tenantId, string userId) => $"{tenantId}\u001f{userId}";

    private static string DayKey(string tenantId, string userId, DateOnly day)
        => $"{UserKey(tenantId, userId)}\u001f{day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}";

    private sealed class ConsentDocument
    {
        [BsonId]
        public string Id { get; set; } = string.Empty;

        public string Version { get; set; } = string.Empty;

        public long AcceptedAtTicks { get; set; }
    }

    private sealed class UsageDocument
    {
        [BsonId]
        public string Id { get; set; } = string.Empty;

        public long Seconds { get; set; }

        public DateTime ExpiresAt { get; set; }
    }
}
