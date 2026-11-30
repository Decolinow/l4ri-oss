using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Microsoft.Extensions.Options;
using StackExchange.Redis;

namespace Lari.AI.Distribution.Redis.Runs;

/// <summary>
/// The shared <see cref="IRunEventSequenceAllocator"/>: one Lua call on <c>lari:run:seq:{runId}</c> that raises the counter to the
/// caller's floor when it is below it, increments it and refreshes its TTL, so two processes (the one that runs the loop and one that
/// publishes the end of a background action or a decision) never draw the same number. The key expires after
/// <see cref="RedisEventBusOptions.FenceRetention"/>; a run that comes back after that re-seeds it from the floor every caller passes
/// (the owner its own high-water mark, a foreign publisher the last sequence in the bus and the history), so a lapse can leave a gap
/// and never a duplicate.
/// </summary>
public sealed class RedisRunEventSequenceAllocator : IRunEventSequenceAllocator
{
    private const string KeyPrefix = "lari:run:seq:";

    // KEYS[1] counter; ARGV[1] floor, ARGV[2] ttl in seconds. Returns the new sequence.
    internal const string AllocateScript = """
        local current = tonumber(redis.call('get', KEYS[1]) or '0')
        if current < tonumber(ARGV[1]) then
            current = tonumber(ARGV[1])
        end
        current = current + 1
        redis.call('set', KEYS[1], string.format('%.0f', current), 'EX', ARGV[2])
        return current
        """;

    private readonly IConnectionMultiplexer _redis;
    private readonly long _ttlSeconds;

    /// <summary>Creates the allocator.</summary>
    /// <param name="redis">The Redis connection.</param>
    /// <param name="options">Supplies <see cref="RedisEventBusOptions.FenceRetention"/>, the TTL of the counter key; the defaults when <see langword="null"/>.</param>
    public RedisRunEventSequenceAllocator(IConnectionMultiplexer redis, IOptions<RedisEventBusOptions>? options = null)
    {
        _redis = redis;
        _ttlSeconds = (long)(options?.Value.FenceRetention ?? new RedisEventBusOptions().FenceRetention).TotalSeconds;
    }

    /// <inheritdoc />
    public async ValueTask<long> NextAsync(AgentRunId runId, long atLeast, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var result = await _redis.GetDatabase().ScriptEvaluateAsync(
            AllocateScript,
            [(RedisKey)$"{KeyPrefix}{runId}"],
            [(RedisValue)Math.Max(0, atLeast), (RedisValue)_ttlSeconds]).ConfigureAwait(false);
        return (long)result;
    }
}
