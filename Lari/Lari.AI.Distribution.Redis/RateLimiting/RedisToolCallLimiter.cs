using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;

namespace Lari.AI.Distribution.Redis.RateLimiting;

/// <summary>
/// An <see cref="IToolCallLimiter"/> whose counts live in Redis, so the per-minute and the concurrency limit of a tool hold across every
/// replica of the host. For one tenant and tool two sorted sets are kept under one hash tag: the calls that started in the last minute
/// (scored by their start) and the calls in flight (scored by the moment their place lapses). One Lua call per request drops what has
/// aged out, checks both limits and takes the place, reading the Redis clock, never a replica's. The place of a call that never ends (its
/// process died) lapses after <see cref="RedisToolCallLimiterOptions.LeaseTtl"/>, so a crash does not hold a concurrency slot for ever.
/// </summary>
/// <remarks>
/// When Redis does not answer within <see cref="RedisToolCallLimiterOptions.Timeout"/>, or fails, the call is judged by an in-process count
/// like the one used without Redis (the limit is then per replica until Redis answers again), and Redis is left alone for the cooldown of
/// the shared <see cref="RedisRateLimiterCircuit"/> after consecutive failures. A tool without a limit never touches Redis.
/// </remarks>
public sealed class RedisToolCallLimiter : IToolCallLimiter
{
    internal const string KeyPrefix = "lari:toollimit:";

    // KEYS[1] the starts in the window, KEYS[2] the calls in flight. ARGV: window ms, calls per minute (0 = none), concurrency (0 = none),
    // lease ttl ms, call id. Returns 0 (granted), 1 (rate), 2 (concurrency).
    internal const string AcquireScript = """
        local t = redis.call('TIME')
        local nowMs = tonumber(t[1]) * 1000 + math.floor(tonumber(t[2]) / 1000)
        local windowMs = tonumber(ARGV[1])
        local perMinute = tonumber(ARGV[2])
        local concurrency = tonumber(ARGV[3])
        local ttlMs = tonumber(ARGV[4])
        if perMinute > 0 then
          redis.call('ZREMRANGEBYSCORE', KEYS[1], '-inf', nowMs - windowMs)
          if redis.call('ZCARD', KEYS[1]) >= perMinute then return 1 end
        end
        if concurrency > 0 then
          redis.call('ZREMRANGEBYSCORE', KEYS[2], '-inf', nowMs)
          if redis.call('ZCARD', KEYS[2]) >= concurrency then return 2 end
        end
        if perMinute > 0 then
          redis.call('ZADD', KEYS[1], nowMs, ARGV[5])
          redis.call('PEXPIRE', KEYS[1], windowMs * 2)
        end
        if concurrency > 0 then
          redis.call('ZADD', KEYS[2], nowMs + ttlMs, ARGV[5])
          redis.call('PEXPIRE', KEYS[2], ttlMs * 2)
        end
        return 0
        """;

    private static readonly TimeSpan Window = TimeSpan.FromMinutes(1);

    private readonly Func<IDatabase> _database;
    private readonly RedisToolCallLimiterOptions _options;
    private readonly IToolCallLimiter _local;
    private readonly RedisRateLimiterCircuit _circuit;

    /// <summary>Creates the limiter.</summary>
    /// <param name="connection">The shared Redis connection.</param>
    /// <param name="local">The in-process limiter that judges the call while Redis does not answer; a new in-memory limiter when <see langword="null"/>.</param>
    /// <param name="options">Timeout, cooldown and lease time; the defaults when <see langword="null"/>.</param>
    /// <param name="circuit">The failure state shared with the other Redis limiters of the host; a state of its own when <see langword="null"/>.</param>
    /// <param name="logger">Receives the warning of a Redis failure; none when <see langword="null"/>.</param>
    public RedisToolCallLimiter(
        IConnectionMultiplexer connection,
        IToolCallLimiter? local = null,
        RedisToolCallLimiterOptions? options = null,
        RedisRateLimiterCircuit? circuit = null,
        ILogger<RedisToolCallLimiter>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(connection);
        _database = () => connection.GetDatabase();
        _options = options ?? new RedisToolCallLimiterOptions();
        _local = local ?? new Lari.AI.Core.Tools.Limits.InMemoryToolCallLimiter();
        _circuit = circuit ?? new RedisRateLimiterCircuit(failuresBeforeOpen: RedisRateLimiterCircuit.DefaultFailuresBeforeOpen, logger: logger);
    }

    /// <inheritdoc />
    public async ValueTask<ToolCallPermit> TryEnterAsync(string tenantId, ToolDescriptor descriptor, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        var perMinute = descriptor.MaxCallsPerMinute is > 0 ? descriptor.MaxCallsPerMinute!.Value : 0;
        var concurrency = descriptor.MaxConcurrency is > 0 ? descriptor.MaxConcurrency!.Value : 0;
        if (perMinute == 0 && concurrency == 0)
        {
            return ToolCallPermit.Unlimited;
        }

        if (_circuit.IsOpen)
        {
            return await _local.TryEnterAsync(tenantId, descriptor, cancellationToken).ConfigureAwait(false);
        }

        var id = Guid.NewGuid().ToString("N");
        var tag = $"{{{(string.IsNullOrEmpty(tenantId) ? "default" : tenantId)}|{descriptor.Name.ToLowerInvariant()}}}";
        RedisKey starts = $"{KeyPrefix}{tag}:starts";
        RedisKey inFlight = $"{KeyPrefix}{tag}:flight";
        long answer;
        try
        {
            var database = _database();
            answer = (long)await database
                .ScriptEvaluateAsync(
                    AcquireScript,
                    [starts, inFlight],
                    [(long)Window.TotalMilliseconds, perMinute, concurrency, (long)_options.LeaseTtl.TotalMilliseconds, id])
                .WaitAsync(_options.Timeout, cancellationToken)
                .ConfigureAwait(false);
            _circuit.RecordSuccess();
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _circuit.RecordFailure(_options.Cooldown, _options.Timeout, exception);
            return await _local.TryEnterAsync(tenantId, descriptor, cancellationToken).ConfigureAwait(false);
        }

        return answer switch
        {
            0 when concurrency == 0 => ToolCallPermit.Unlimited,
            0 => ToolCallPermit.Granted(() => ReleaseAsync(inFlight, id)),
            1 => ToolCallPermit.Refused(ToolCallPermit.RateReason),
            _ => ToolCallPermit.Refused(ToolCallPermit.ConcurrencyReason)
        };
    }

    private async ValueTask ReleaseAsync(RedisKey inFlight, string id)
    {
        try
        {
            await _database().SortedSetRemoveAsync(inFlight, id).WaitAsync(_options.Timeout).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // The place lapses by itself after the lease time; a failed release must not fail a call that already ran.
        }
    }
}

/// <summary>Settings of <see cref="RedisToolCallLimiter"/>.</summary>
public sealed class RedisToolCallLimiterOptions
{
    /// <summary>How long Redis may take before the in-process limiter judges the call. Default 100 ms.</summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromMilliseconds(100);

    /// <summary>How long Redis is left alone after repeated failures. Default 2 seconds.</summary>
    public TimeSpan Cooldown { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// How long the place of a call in flight is held when the call never reports its end (the process died). A call longer than this stops
    /// counting against the concurrency limit once it lapses. Default 15 minutes.
    /// </summary>
    public TimeSpan LeaseTtl { get; set; } = TimeSpan.FromMinutes(15);
}
