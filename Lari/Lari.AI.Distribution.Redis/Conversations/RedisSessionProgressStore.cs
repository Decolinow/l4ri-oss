using System.Text.Json;
using Lari.AI.Core.Conversations.Domain;
using Lari.AI.Core.Conversations.Ports;
using StackExchange.Redis;

namespace Lari.AI.Distribution.Redis.Conversations;

/// <summary>
/// Shared job progress of conversations. One Redis hash per session (<c>lari:session:progress:{tenant}:{session}</c>) holds the newest report
/// of each job as a field; every entry carries its own end of life and the hash expires with its last entry, so nothing outlives the
/// progress it describes.
/// </summary>
public sealed class RedisSessionProgressStore(IConnectionMultiplexer redis, TimeProvider? clock = null) : ISessionProgressStore
{
    private const string KeyPrefix = "lari:session:progress:";
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    /// <inheritdoc/>
    /// <remarks>Writes the job as a hash field and lets the hash live until the latest end of its entries.</remarks>
    public async ValueTask SetAsync(
        string tenantId, Guid sessionId, MediaJobProgressUpdate update, DateTimeOffset expiresAt, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var database = redis.GetDatabase();
        var key = Key(tenantId, sessionId);
        await database.HashSetAsync(key, update.Progress.JobId, JsonSerializer.Serialize(new Stored(update, expiresAt)));
        var lifetime = expiresAt - _clock.GetUtcNow();
        if (lifetime > TimeSpan.Zero)
        {
            // A key without an expiry takes this one; one that has an expiry only moves it later, so a short-lived entry never cuts a longer one.
            await database.KeyExpireAsync(key, lifetime, ExpireWhen.HasNoExpiry);
            await database.KeyExpireAsync(key, lifetime, ExpireWhen.GreaterThanCurrentExpiry);
        }
    }

    /// <inheritdoc/>
    /// <remarks>Reads the hash and removes the entries whose end has passed.</remarks>
    public async ValueTask<IReadOnlyList<MediaJobProgressUpdate>> ListAsync(
        string tenantId, Guid sessionId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var database = redis.GetDatabase();
        var key = Key(tenantId, sessionId);
        var now = _clock.GetUtcNow();
        var live = new List<MediaJobProgressUpdate>();
        var ended = new List<RedisValue>();
        foreach (var entry in await database.HashGetAllAsync(key))
        {
            Stored? stored;
            try
            {
                stored = JsonSerializer.Deserialize<Stored>(entry.Value.ToString());
            }
            catch (JsonException)
            {
                stored = null;
            }

            if (stored is null || stored.ExpiresAt <= now)
            {
                ended.Add(entry.Name);
            }
            else
            {
                live.Add(stored.Update);
            }
        }

        if (ended.Count > 0)
        {
            await database.HashDeleteAsync(key, [.. ended]);
        }

        return live.OrderBy(update => update.Revision).ToArray();
    }

    /// <inheritdoc/>
    public async ValueTask RemoveAsync(string tenantId, Guid sessionId, string jobId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await redis.GetDatabase().HashDeleteAsync(Key(tenantId, sessionId), jobId);
    }

    private static RedisKey Key(string tenantId, Guid sessionId) => $"{KeyPrefix}{tenantId}:{sessionId:N}";

    private sealed record Stored(MediaJobProgressUpdate Update, DateTimeOffset ExpiresAt);
}
