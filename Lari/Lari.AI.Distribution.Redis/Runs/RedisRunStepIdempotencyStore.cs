using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using StackExchange.Redis;

namespace Lari.AI.Distribution.Redis.Runs;

/// <summary>
/// <see cref="IRunStepIdempotencyStore"/> over Redis, for hosts that keep run coordination in Redis. Every state change is one
/// Lua script, so two nodes racing on the same step cannot both be told they began it. Rows expire by themselves after the
/// retention time (7 days by default); <see cref="RemoveExpiredAsync"/> is for a host that wants an earlier cutoff.
/// </summary>
/// <remarks>
/// A row is a hash: <c>created</c> (Unix ms), <c>completed</c> (0 or 1), <c>error</c> (0 or 1), <c>response</c> and
/// <c>completedAt</c> (Unix ms). The response is whatever the pipeline hands over, already bounded.
/// </remarks>
public sealed class RedisRunStepIdempotencyStore : IRunStepIdempotencyStore
{
    private const string KeyPrefix = "lari:run-step:";

    /// <summary>How long a begun, uncompleted step keeps its owner. Longer than the longest tool call.</summary>
    public static readonly TimeSpan DefaultBeginLease = TimeSpan.FromMinutes(5);

    /// <summary>How long a row lives after it was last written: 7 days.</summary>
    public static readonly TimeSpan DefaultRetention = TimeSpan.FromDays(7);

    // KEYS[1] row; ARGV: now (ms), expiredBefore (ms), retention (ms).
    // Wins when the row does not exist, or when it was begun, never completed, and its lease has passed.
    private const string BeginScript = """
        local created = redis.call('HGET', KEYS[1], 'created')
        if not created then
          redis.call('HSET', KEYS[1], 'created', ARGV[1], 'completed', '0', 'error', '0', 'response', '')
          redis.call('PEXPIRE', KEYS[1], ARGV[3])
          return 1
        end
        if redis.call('HGET', KEYS[1], 'completed') == '0' and tonumber(created) < tonumber(ARGV[2]) then
          redis.call('HSET', KEYS[1], 'created', ARGV[1])
          redis.call('PEXPIRE', KEYS[1], ARGV[3])
          return 1
        end
        return 0
        """;

    // KEYS[1] row; ARGV: isError (0/1), response, now (ms), retention (ms). Does nothing when the step was never begun.
    private const string CompleteScript = """
        if redis.call('EXISTS', KEYS[1]) == 0 then
          return 0
        end
        redis.call('HSET', KEYS[1], 'completed', '1', 'error', ARGV[1], 'response', ARGV[2], 'completedAt', ARGV[3])
        redis.call('PEXPIRE', KEYS[1], ARGV[4])
        return 1
        """;

    private readonly IConnectionMultiplexer _redis;
    private readonly TimeSpan _retention;
    private readonly TimeProvider _clock;
    private readonly TimeSpan _beginLease;

    /// <summary>Creates the store.</summary>
    /// <param name="redis">The Redis connection.</param>
    /// <param name="retention">Lifetime of a row; <see cref="DefaultRetention"/> when <see langword="null"/>.</param>
    /// <param name="clock">Time source; <see cref="TimeProvider.System"/> when <see langword="null"/>.</param>
    /// <param name="beginLease">How long a begun, uncompleted step keeps its owner; <see cref="DefaultBeginLease"/> when <see langword="null"/>.</param>
    public RedisRunStepIdempotencyStore(
        IConnectionMultiplexer redis,
        TimeSpan? retention = null,
        TimeProvider? clock = null,
        TimeSpan? beginLease = null)
    {
        _redis = redis;
        _retention = retention ?? DefaultRetention;
        _clock = clock ?? TimeProvider.System;
        _beginLease = beginLease ?? DefaultBeginLease;
    }

    /// <inheritdoc/>
    /// <remarks>One script decides: the caller wins when the row is new, or when it was begun, never completed and the begin lease has passed (the new owner takes it over).</remarks>
    public async ValueTask<bool> TryBeginAsync(
        AgentRunId runId,
        string stepType,
        string stepKey,
        CancellationToken cancellationToken = default)
    {
        var now = _clock.GetUtcNow().ToUnixTimeMilliseconds();
        var won = await _redis.GetDatabase().ScriptEvaluateAsync(
            BeginScript,
            [Key(runId, stepType, stepKey)],
            [now, now - (long)_beginLease.TotalMilliseconds, (long)_retention.TotalMilliseconds]);
        return (long)won == 1;
    }

    /// <inheritdoc/>
    /// <remarks>One script stores the response and the outcome and renews the TTL; it does nothing when the step was never begun.</remarks>
    public async ValueTask CompleteAsync(
        AgentRunId runId,
        string stepType,
        string stepKey,
        string response,
        bool isError,
        CancellationToken cancellationToken = default)
        => await _redis.GetDatabase().ScriptEvaluateAsync(
            CompleteScript,
            [Key(runId, stepType, stepKey)],
            [isError ? "1" : "0", response, _clock.GetUtcNow().ToUnixTimeMilliseconds(), (long)_retention.TotalMilliseconds]);

    /// <summary>
    /// Deletes completed rows older than the cutoff by scanning this store's keys (never <c>KEYS</c>, never a flush). Redis
    /// also expires every row by itself after the retention time, so a host does not need to call this to keep Redis bounded.
    /// </summary>
    public async ValueTask<int> RemoveExpiredAsync(DateTimeOffset completedBefore, CancellationToken cancellationToken = default)
    {
        var database = _redis.GetDatabase();
        var cutoff = completedBefore.ToUnixTimeMilliseconds();
        var removed = 0;
        foreach (var endpoint in _redis.GetEndPoints())
        {
            var server = _redis.GetServer(endpoint);
            if (server.IsReplica)
            {
                continue;
            }

            await foreach (var key in server.KeysAsync(pattern: KeyPrefix + "*"))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var values = await database.HashGetAsync(key, ["completed", "completedAt"]);
                if (values[0] == "1" && values[1].TryParse(out long completedAt) && completedAt < cutoff
                    && await database.KeyDeleteAsync(key))
                {
                    removed++;
                }
            }
        }

        return removed;
    }

    /// <inheritdoc/>
    /// <remarks>Returns <see langword="null"/> when no row exists (never begun, or expired).</remarks>
    public async ValueTask<RunStepIdempotencyRecord?> GetAsync(
        AgentRunId runId,
        string stepType,
        string stepKey,
        CancellationToken cancellationToken = default)
    {
        var fields = (await _redis.GetDatabase().HashGetAllAsync(Key(runId, stepType, stepKey)))
            .ToDictionary(entry => entry.Name.ToString(), entry => entry.Value.ToString(), StringComparer.Ordinal);
        if (fields.Count == 0)
        {
            return null;
        }

        return new RunStepIdempotencyRecord(
            runId,
            stepType,
            stepKey,
            DateTimeOffset.FromUnixTimeMilliseconds(long.Parse(fields["created"])))
        {
            Completed = fields.GetValueOrDefault("completed") == "1",
            IsError = fields.GetValueOrDefault("error") == "1",
            Response = fields.GetValueOrDefault("response") ?? string.Empty,
            CompletedAt = fields.TryGetValue("completedAt", out var completedAt)
                ? DateTimeOffset.FromUnixTimeMilliseconds(long.Parse(completedAt))
                : null
        };
    }

    private static RedisKey Key(AgentRunId runId, string stepType, string stepKey)
        => $"{KeyPrefix}{runId.Value:N}:{stepType}:{Uri.EscapeDataString(stepKey)}";
}
