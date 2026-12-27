using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using StackExchange.Redis;

namespace Lari.AI.Distribution.Redis.Runs;

/// <summary>
/// Cross-node cancellation flag: whichever API instance actually owns the
/// run's <c>DistributedAgentRunOrchestrator</c>
/// lease polls this, so the flag has to be visible to every node, not just
/// the one that received the client's cancel request.
/// </summary>
public sealed class RedisRunCancellationStore : IRunCancellationStore
{
    private const string KeyPrefix = "lari:run:cancel:";

    // Bounds how long a stale flag can outlive a run that never observed it
    // (e.g. it completed on its own in the same instant). A run that waits in a
    // queue reads the flag when a worker takes it, so the flag has to outlast
    // any realistic wait; the worker that ends the run clears it.
    private static readonly TimeSpan FlagTtl = TimeSpan.FromHours(24);

    private readonly IConnectionMultiplexer _redis;

    /// <summary>Creates the store.</summary>
    /// <param name="redis">The Redis connection.</param>
    public RedisRunCancellationStore(IConnectionMultiplexer redis)
    {
        _redis = redis;
    }

    /// <inheritdoc/>
    /// <remarks>Sets <c>lari:run:cancel:{runId}</c> with a 24 hour TTL; asking again renews the TTL.</remarks>
    public async ValueTask RequestCancellationAsync(AgentRunId runId, CancellationToken cancellationToken = default)
    {
        var db = _redis.GetDatabase();
        await db.StringSetAsync(Key(runId), true, FlagTtl);
    }

    /// <inheritdoc/>
    /// <remarks><see langword="true"/> while the flag key exists.</remarks>
    public async ValueTask<bool> IsCancellationRequestedAsync(AgentRunId runId, CancellationToken cancellationToken = default)
    {
        var db = _redis.GetDatabase();
        return await db.KeyExistsAsync(Key(runId));
    }

    /// <inheritdoc/>
    /// <remarks>Deletes the flag key; does nothing when it is absent.</remarks>
    public async ValueTask ClearAsync(AgentRunId runId, CancellationToken cancellationToken = default)
    {
        var db = _redis.GetDatabase();
        await db.KeyDeleteAsync(Key(runId));
    }

    private static string Key(AgentRunId runId) => $"{KeyPrefix}{runId.Value}";
}
