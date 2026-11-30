using System.Globalization;
using System.Text;
using Lari.AI.Core.Identity.Caching;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Distribution.Redis.Monitoring;
using StackExchange.Redis;

namespace Lari.AI.Distribution.Redis.Identity;

/// <summary>
/// The shared layer of the access cache on Redis (<see cref="IAccessCacheBackend"/>): per tenant one epoch counter
/// (<c>lari:acp:{tenant}:epoch</c>) and one value per user (<c>lari:acp:{tenant}:acc:{userId}</c>, with a lifetime). The tenant is the hash
/// tag, so the keys a script touches share one slot and the scripts are valid on a cluster. Redis stores only opaque strings: the values are
/// serialised and authenticated above this class, and the keys never carry an e-mail, a name or a token.
/// </summary>
/// <remarks>
/// A missing epoch is seeded from the Redis clock (microseconds), by the read and by the bump, so the epoch never goes back after a restart
/// or a flush of the server (the lock epochs of this project are seeded the same way). A value is written only while the epoch still equals the
/// one the caller read (a script), so a lookup that raced with a change can never store the old answer under the new epoch. A bump increments
/// the epoch and announces <c>{tenant}:{epoch}</c> on <see cref="Channel"/> in the same script. The connection is resolved on first use, inside
/// the caller's timeout and failure handling, so a Redis that is down at start changes nothing. Every failure is thrown to the caller (the
/// caching resolver owns the circuit and the fallback); the memory-pressure signal (<see cref="IRedisMemoryPressure"/>) makes a write skipped.
/// </remarks>
public sealed class RedisAccessCacheBackend : IAccessCacheBackend
{
    /// <summary>The pub/sub channel of invalidation announcements; a message is <c>{tenant}:{epoch}</c> and carries no user data.</summary>
    public const string Channel = "lari:acp:inval";

    // KEYS[1] epoch, KEYS[2] value. Returns { epoch, value or nil }; seeds a missing epoch from the server clock.
    internal const string ReadScript = """
        local e = redis.call('GET', KEYS[1])
        if not e then
            local t = redis.call('TIME')
            redis.call('SET', KEYS[1], string.format('%.0f', t[1] * 1000000 + t[2]), 'NX')
            e = redis.call('GET', KEYS[1])
        end
        local v = redis.call('GET', KEYS[2])
        return { e, v }
        """;

    // KEYS[1] epoch, KEYS[2] value; ARGV[1] expected epoch, ARGV[2] value, ARGV[3] ttl seconds. 1 when stored, 0 when the epoch moved.
    internal const string WriteScript = """
        if redis.call('GET', KEYS[1]) == ARGV[1] then
            redis.call('SET', KEYS[2], ARGV[2], 'EX', ARGV[3])
            return 1
        end
        return 0
        """;

    // KEYS[1] epoch; ARGV[1] channel, ARGV[2] encoded tenant. Increments (or seeds from the clock) and announces. Returns the new epoch.
    internal const string BumpScript = """
        local nxt
        if redis.call('EXISTS', KEYS[1]) == 1 then
            nxt = redis.call('INCR', KEYS[1])
        else
            local t = redis.call('TIME')
            nxt = t[1] * 1000000 + t[2]
            redis.call('SET', KEYS[1], string.format('%.0f', nxt))
        end
        redis.call('PUBLISH', ARGV[1], ARGV[2] .. ':' .. string.format('%.0f', nxt))
        return string.format('%.0f', nxt)
        """;

    private readonly Func<IConnectionMultiplexer> _redis;
    private readonly AccessCacheOptions _options;
    private readonly IRedisMemoryPressure? _pressure;
    private IDatabase? _database;
    private volatile bool _feedHealthy;

    /// <summary>Creates the backend.</summary>
    /// <param name="redis">Resolves the connection on first use (a Redis that is down at start changes nothing).</param>
    /// <param name="options">The access cache options; <c>L2Ttl</c> is the lifetime of a stored value.</param>
    /// <param name="pressure">When it reports memory above the high watermark, writes are skipped; no check when <see langword="null"/>.</param>
    public RedisAccessCacheBackend(Func<IConnectionMultiplexer> redis, AccessCacheOptions options, IRedisMemoryPressure? pressure = null)
    {
        ArgumentNullException.ThrowIfNull(redis);
        ArgumentNullException.ThrowIfNull(options);
        _redis = redis;
        _options = options;
        _pressure = pressure;
    }

    /// <inheritdoc/>
    /// <remarks><see langword="true"/> only while <see cref="RedisAccessInvalidationSubscriber"/> is connected to the invalidation channel.</remarks>
    public bool IsInvalidationFeedHealthy => _feedHealthy;

    /// <inheritdoc/>
    public event Action<AccessInvalidationNotice>? Invalidated;

    /// <summary>The multiplexer, resolved on first use off the caller's thread (opening a connection to a Redis that is down can block).</summary>
    internal ValueTask<IConnectionMultiplexer> ConnectionAsync()
        => new(Task.Run(_redis));

    internal void SetFeedHealthy(bool healthy) => _feedHealthy = healthy;

    internal void RaiseInvalidated(AccessInvalidationNotice notice) => Invalidated?.Invoke(notice);

    /// <inheritdoc/>
    /// <remarks>One script call that seeds a missing epoch from the Redis clock and returns the epoch with the stored value (or none).</remarks>
    public async ValueTask<AccessCacheRead> ReadAsync(string tenantId, string userId, CancellationToken cancellationToken = default)
    {
        var database = await DatabaseAsync();
        var result = (RedisResult[]?)await database.ScriptEvaluateAsync(
            ReadScript,
            [EpochKey(tenantId), ValueKey(tenantId, userId)]).WaitAsync(cancellationToken)
            ?? throw new InvalidOperationException("The access cache read returned nothing.");
        var epoch = long.Parse((string)result[0]!, CultureInfo.InvariantCulture);
        var value = result[1].IsNull ? null : (string?)result[1];
        return new AccessCacheRead(epoch, value);
    }

    /// <inheritdoc/>
    /// <remarks>A script stores the value with the configured lifetime only while the epoch still equals <paramref name="expectedEpoch"/>; the write is skipped without any Redis call when memory is above the high watermark.</remarks>
    public async ValueTask<AccessCacheWriteOutcome> WriteAsync(
        string tenantId,
        string userId,
        long expectedEpoch,
        string value,
        CancellationToken cancellationToken = default)
    {
        if (_pressure?.IsAboveHighWatermark == true)
        {
            return AccessCacheWriteOutcome.Skipped;
        }

        var database = await DatabaseAsync();
        var stored = (long)await database.ScriptEvaluateAsync(
            WriteScript,
            [EpochKey(tenantId), ValueKey(tenantId, userId)],
            [expectedEpoch.ToString(CultureInfo.InvariantCulture), value, ((long)_options.L2Ttl.TotalSeconds).ToString(CultureInfo.InvariantCulture)])
            .WaitAsync(cancellationToken);
        return stored == 1 ? AccessCacheWriteOutcome.Stored : AccessCacheWriteOutcome.EpochChanged;
    }

    /// <inheritdoc/>
    /// <remarks>One script increments the tenant's epoch (or seeds it from the Redis clock) and publishes <c>{tenant}:{epoch}</c> on <see cref="Channel"/>.</remarks>
    public async ValueTask<long> BumpAsync(string tenantId, CancellationToken cancellationToken = default)
    {
        var database = await DatabaseAsync();
        var epoch = (string?)await database.ScriptEvaluateAsync(
            BumpScript,
            [EpochKey(tenantId)],
            [Channel, EncodeSegment(tenantId, lower: true)]).WaitAsync(cancellationToken)
            ?? throw new InvalidOperationException("The access cache bump returned nothing.");
        return long.Parse(epoch, CultureInfo.InvariantCulture);
    }

    /// <summary>The key of a tenant's epoch counter.</summary>
    /// <param name="tenantId">The tenant (lower-cased and percent-encoded).</param>
    /// <returns><c>lari:acp:{tenant}:epoch</c>, with the tenant as the cluster hash tag.</returns>
    public static string EpochKey(string tenantId) => $"lari:acp:{{{EncodeSegment(tenantId, lower: true)}}}:epoch";

    /// <summary>The key of a user's cached access value.</summary>
    /// <param name="tenantId">The tenant (lower-cased and percent-encoded).</param>
    /// <param name="userId">The user id (percent-encoded, case kept).</param>
    /// <returns><c>lari:acp:{tenant}:acc:{userId}</c>, with the tenant as the cluster hash tag.</returns>
    public static string ValueKey(string tenantId, string userId)
        => $"lari:acp:{{{EncodeSegment(tenantId, lower: true)}}}:acc:{EncodeSegment(userId, lower: false)}";

    /// <summary>
    /// Every character outside <c>[a-z0-9_-]</c> (and outside <c>[A-Z]</c> when the case is kept) percent-encoded, so the braces and colons of a
    /// key always delimit the segment. The tenant is lower case; a user id keeps its case.
    /// </summary>
    internal static string EncodeSegment(string value, bool lower)
    {
        var builder = new StringBuilder(value.Length);
        foreach (var rune in (lower ? value.ToLowerInvariant() : value).EnumerateRunes())
        {
            if (rune.IsAscii && (char.IsAsciiLetterLower((char)rune.Value) || char.IsAsciiDigit((char)rune.Value)
                || rune.Value is '_' or '-' || (!lower && char.IsAsciiLetterUpper((char)rune.Value))))
            {
                builder.Append((char)rune.Value);
            }
            else
            {
                var bytes = new byte[4];
                var length = rune.EncodeToUtf8(bytes);
                for (var i = 0; i < length; i++)
                {
                    builder.Append('%').Append(bytes[i].ToString("X2", CultureInfo.InvariantCulture));
                }
            }
        }

        return builder.ToString();
    }

    internal static string DecodeSegment(string value) => Uri.UnescapeDataString(value);

    private async ValueTask<IDatabase> DatabaseAsync()
    {
        if (_database is { } cached)
        {
            return cached;
        }

        var connection = await ConnectionAsync();
        return _database = connection.GetDatabase();
    }
}
