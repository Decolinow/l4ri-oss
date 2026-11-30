using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Skills.Ports;
using StackExchange.Redis;

namespace Lari.AI.Distribution.Redis.Skills;

/// <summary>
/// Cross-node per-run skill activation state. A skill activation is short
/// lived and only needs to survive while a run is paused or being resumed, so
/// Redis set entries use a bounded TTL and are explicitly removed at terminal
/// run completion by the orchestrator.
/// </summary>
public sealed class RedisSkillActivationStore(IConnectionMultiplexer redis) : ISkillActivationStore
{
    private const string KeyPrefix = "lari:run:skills:";
    private static readonly TimeSpan ActivationTtl = TimeSpan.FromMinutes(10);

    /// <inheritdoc/>
    /// <remarks>Reads the Redis set <c>lari:run:skills:{runId}</c>; the keys come back as a case-insensitive set.</remarks>
    public async ValueTask<IReadOnlySet<string>> GetActivatedSkillKeysAsync(
        AgentRunId runId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var values = await redis.GetDatabase().SetMembersAsync(Key(runId));
        return values
            .Select(value => value.ToString())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    /// <inheritdoc/>
    /// <remarks>Adds the trimmed key to the set and renews its TTL to 10 minutes.</remarks>
    public async ValueTask ActivateAsync(
        AgentRunId runId,
        string skillKey,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var database = redis.GetDatabase();
        var key = Key(runId);
        await database.SetAddAsync(key, skillKey.Trim());
        await database.KeyExpireAsync(key, ActivationTtl);
    }

    /// <inheritdoc/>
    /// <remarks>Deletes the set; does nothing when it is absent.</remarks>
    public async ValueTask ClearAsync(
        AgentRunId runId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await redis.GetDatabase().KeyDeleteAsync(Key(runId));
    }

    private static RedisKey Key(AgentRunId runId) => $"{KeyPrefix}{runId.Value}";
}
