using System.Threading.RateLimiting;
using Lari.AI.Distribution.Redis.Monitoring;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;

namespace Lari.AI.Distribution.Redis.RateLimiting;

/// <summary>What Redis answered for one request: admitted or refused, and when a refused caller may try again.</summary>
/// <param name="Acquired">True when the permits were taken.</param>
/// <param name="RetryAfter">For a refusal, how long until the oldest segment of the window expires; zero when acquired.</param>
public readonly record struct RedisRateLimitDecision(bool Acquired, TimeSpan RetryAfter);

/// <summary>
/// Remembers that Redis is failing, so every limiter that shares it leaves Redis alone for the cooldown and an outage costs the
/// timeout once per cooldown and not once per request or per partition. It opens only after
/// <see cref="FailuresBeforeOpen"/> failures in a row (a success resets the count), so one slow answer does not move every policy to
/// the per-replica count, and it logs a warning each time it opens. One instance per host (the limiter factory owns it); a limiter
/// created without one has its own.
/// </summary>
public sealed class RedisRateLimiterCircuit
{
    /// <summary>The number of failures in a row that opens a circuit created without an explicit count.</summary>
    public const int DefaultFailuresBeforeOpen = 3;

    private readonly TimeProvider _clock;
    private readonly ILogger? _logger;
    private long _openUntil;
    private int _failures;

    /// <summary>Creates a closed circuit.</summary>
    /// <param name="clock">The clock of the cooldown; the system clock when <see langword="null"/>.</param>
    /// <param name="failuresBeforeOpen">How many failures in a row open the circuit; at least 1.</param>
    /// <param name="logger">Receives the warning written when the circuit opens; none when <see langword="null"/>.</param>
    public RedisRateLimiterCircuit(TimeProvider? clock = null, int failuresBeforeOpen = DefaultFailuresBeforeOpen, ILogger? logger = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(failuresBeforeOpen, 1);
        _clock = clock ?? TimeProvider.System;
        FailuresBeforeOpen = failuresBeforeOpen;
        _logger = logger;
    }

    /// <summary>How many failures in a row open the circuit.</summary>
    public int FailuresBeforeOpen { get; }

    /// <summary>True while a failure is recent enough that Redis is not asked.</summary>
    public bool IsOpen => _clock.GetTimestamp() < Interlocked.Read(ref _openUntil);

    /// <summary>Opens the circuit at once: Redis is not asked for <paramref name="cooldown"/>.</summary>
    public void Trip(TimeSpan cooldown)
        => Interlocked.Exchange(ref _openUntil, _clock.GetTimestamp() + (long)(cooldown.TotalSeconds * _clock.TimestampFrequency));

    /// <summary>Records an answer from Redis: the count of failures in a row starts again.</summary>
    public void RecordSuccess()
    {
        if (Volatile.Read(ref _failures) != 0)
        {
            Interlocked.Exchange(ref _failures, 0);
        }
    }

    /// <summary>
    /// Records a failure. When it is the <see cref="FailuresBeforeOpen"/>th in a row the circuit opens for <paramref name="cooldown"/>
    /// and a warning is logged.
    /// </summary>
    /// <returns><see langword="true"/> when this failure opened the circuit.</returns>
    public bool RecordFailure(TimeSpan cooldown, TimeSpan timeout, Exception cause)
    {
        if (Interlocked.Increment(ref _failures) < FailuresBeforeOpen)
        {
            return false;
        }

        Interlocked.Exchange(ref _failures, 0);
        var wasOpen = IsOpen;
        Trip(cooldown);
        if (!wasOpen && _logger is not null)
        {
            _logger.LogWarning(
                "Redis rate limiting did not answer within {TimeoutMs} ms {Failures} times in a row ({Reason}): every policy counts locally per replica for {CooldownSeconds} s, so the limit is per replica until Redis answers again.",
                (long)timeout.TotalMilliseconds,
                FailuresBeforeOpen,
                cause.GetType().Name,
                cooldown.TotalSeconds);
        }

        return true;
    }
}

/// <summary>
/// A sliding-window limiter whose window lives in Redis, so a limit holds across every replica of the host. One partition (a tenant and
/// user, a client address) is one limiter instance: <c>lari:rl:{policy}:{partition}</c> is a sorted set whose members are the segments of
/// the window (<c>segment:count</c>, scored by the segment number), so one Lua call per request counts the live segments, refuses when
/// the permits do not fit, and otherwise adds them to the current segment. The Lua script reads the Redis clock (<c>TIME</c>), never a
/// replica's, so replicas whose clocks differ agree; the key expires two windows after its last use.
/// </summary>
/// <remarks>
/// When Redis does not answer within <see cref="Timeout"/> (50 ms by default), or answers with an error, the request is judged by a
/// process-local limiter of the same size that this instance keeps (counted in <c>lari.ratelimit.fallback</c>); the effective limit is
/// then the limit times the replicas, the documented behaviour of the <c>process</c> store. After a failure Redis is not asked again for
/// <see cref="Cooldown"/> by any limiter that shares the <see cref="RedisRateLimiterCircuit"/> (the factory of the host gives all of its
/// limiters one), so an outage costs the 50 ms once per cooldown and not on every request. A connection to Redis that is created on the
/// first request is resolved inside that call, so a Redis that is down when the host starts is the same case, not an error.
/// <para>
/// The ASP.NET Core rate-limiting middleware first calls the synchronous <see cref="RateLimiter.AttemptAcquire"/> and, when that is refused, awaits
/// <see cref="RateLimiter.AcquireAsync"/>. A Redis call must not block a thread, so <see cref="RateLimiter.AttemptAcquire"/> never touches Redis and never
/// admits: it answers "not now" (no metadata), which sends the middleware to <see cref="RateLimiter.AcquireAsync"/>, where the one Redis call
/// of the request is made. The request is therefore counted once, and a synchronous caller of this limiter is always told to wait.
/// </para>
/// </remarks>
public sealed class RedisSlidingWindowRateLimiter : RateLimiter
{
    /// <summary>The default time Redis may take before the local limiter judges the request.</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromMilliseconds(50);

    /// <summary>The default time Redis is left alone after a failure.</summary>
    public static readonly TimeSpan DefaultCooldown = TimeSpan.FromSeconds(2);

    internal const string KeyPrefix = "lari:rl:";

    // KEYS[1] the window; ARGV: permit limit, window in ms, segments per window, permits wanted.
    // Returns {acquired (1 or 0), used after the call, retry-after in ms}. The key expires two windows after its last use.
    internal const string Script = """
        local t = redis.call('TIME')
        local nowMs = tonumber(t[1]) * 1000 + math.floor(tonumber(t[2]) / 1000)
        local limit = tonumber(ARGV[1])
        local windowMs = tonumber(ARGV[2])
        local segments = tonumber(ARGV[3])
        local permits = tonumber(ARGV[4])
        local segMs = math.max(1, math.floor(windowMs / segments))
        local seg = math.floor(nowMs / segMs)
        local oldest = seg - segments + 1
        redis.call('ZREMRANGEBYSCORE', KEYS[1], '-inf', oldest - 1)
        local members = redis.call('ZRANGE', KEYS[1], 0, -1)
        local used = 0
        local current = nil
        local currentCount = 0
        local firstSeg = nil
        for _, member in ipairs(members) do
          local s, c = string.match(member, '^(%d+):(%d+)$')
          s = tonumber(s)
          c = tonumber(c)
          used = used + c
          if firstSeg == nil or s < firstSeg then firstSeg = s end
          if s == seg then
            current = member
            currentCount = c
          end
        end
        if used + permits > limit then
          local retryMs = windowMs
          if firstSeg ~= nil then
            retryMs = math.max(1, (firstSeg + segments) * segMs - nowMs)
          end
          return {0, used, retryMs}
        end
        if current ~= nil then
          redis.call('ZREM', KEYS[1], current)
        end
        redis.call('ZADD', KEYS[1], seg, seg .. ':' .. (currentCount + permits))
        redis.call('PEXPIRE', KEYS[1], windowMs * 2)
        return {1, used + permits, 0}
        """;

    private readonly Func<int, CancellationToken, Task<RedisRateLimitDecision>> _call;
    private readonly SlidingWindowRateLimiter _fallback;
    private readonly TimeProvider _clock;
    private readonly RedisRateLimiterCircuit _circuit;
    private readonly string _policy;
    private readonly int _permitLimit;
    private long _lastUsed;
    private long _redisAcquired;
    private long _redisRejected;
    private int _disposed;

    /// <summary>Creates a limiter over the partition <paramref name="partitionKey"/> of <paramref name="policy"/> on <paramref name="database"/>.</summary>
    /// <param name="database">The Redis database (the limiter calls it per request, so it never holds a connection of its own).</param>
    /// <param name="policy">The name of the rate-limit policy, part of the key.</param>
    /// <param name="partitionKey">The tenant and user, or the client address, the limit is per.</param>
    /// <param name="permitLimit">Permits per window.</param>
    /// <param name="window">The length of the window.</param>
    /// <param name="segmentsPerWindow">How many segments the window slides by (1 is a fixed window).</param>
/// <param name="timeout">How long Redis may take before the local limiter judges the request; <see cref="DefaultTimeout"/> when <see langword="null"/>.</param>
/// <param name="cooldown">How long Redis is left alone after a failure; <see cref="DefaultCooldown"/> when <see langword="null"/>.</param>
/// <param name="clock">Time source of the local fallback limiter; <see cref="TimeProvider.System"/> when <see langword="null"/>.</param>
/// <param name="circuit">The failure state shared with other limiters; a state of its own when <see langword="null"/>.</param>
    public RedisSlidingWindowRateLimiter(
        IDatabase database,
        string policy,
        string partitionKey,
        int permitLimit,
        TimeSpan window,
        int segmentsPerWindow,
        TimeSpan? timeout = null,
        TimeSpan? cooldown = null,
        TimeProvider? clock = null,
        RedisRateLimiterCircuit? circuit = null)
        : this(
            () => ValueTask.FromResult(database ?? throw new ArgumentNullException(nameof(database))),
            policy,
            partitionKey,
            permitLimit,
            window,
            segmentsPerWindow,
            timeout,
            cooldown,
            clock,
            circuit)
    {
    }

    /// <summary>
    /// Creates a limiter that gets its Redis database on each request from <paramref name="database"/>: a host that connects lazily
    /// resolves the connection there, inside the request's timeout and failure handling, instead of when the limiter is created.
    /// </summary>
    public RedisSlidingWindowRateLimiter(
        Func<ValueTask<IDatabase>> database,
        string policy,
        string partitionKey,
        int permitLimit,
        TimeSpan window,
        int segmentsPerWindow,
        TimeSpan? timeout = null,
        TimeSpan? cooldown = null,
        TimeProvider? clock = null,
        RedisRateLimiterCircuit? circuit = null)
        : this(
            CreateCall(database, KeyOf(policy, partitionKey), permitLimit, window, segmentsPerWindow),
            policy,
            permitLimit,
            window,
            segmentsPerWindow,
            timeout,
            cooldown,
            clock,
            circuit)
    {
    }

    /// <summary>
    /// Creates a limiter whose Redis call is <paramref name="call"/> (permits wanted, cancellation) instead of the Lua script: a seam for tests
    /// and for a host that talks to Redis in its own way. The fallback and the timeout behave as with the script.
    /// </summary>
    public RedisSlidingWindowRateLimiter(
        Func<int, CancellationToken, Task<RedisRateLimitDecision>> call,
        string policy,
        int permitLimit,
        TimeSpan window,
        int segmentsPerWindow,
        TimeSpan? timeout = null,
        TimeSpan? cooldown = null,
        TimeProvider? clock = null,
        RedisRateLimiterCircuit? circuit = null)
    {
        ArgumentNullException.ThrowIfNull(call);
        ArgumentException.ThrowIfNullOrWhiteSpace(policy);
        ArgumentOutOfRangeException.ThrowIfLessThan(permitLimit, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(segmentsPerWindow, 1);
        if (window <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(window), "The window must be longer than zero.");
        }

        _call = call;
        _policy = policy;
        _permitLimit = permitLimit;
        Timeout = timeout ?? DefaultTimeout;
        Cooldown = cooldown ?? DefaultCooldown;
        _clock = clock ?? TimeProvider.System;
        _circuit = circuit ?? new RedisRateLimiterCircuit(_clock);
        _lastUsed = _clock.GetTimestamp();
        _fallback = new SlidingWindowRateLimiter(new SlidingWindowRateLimiterOptions
        {
            PermitLimit = permitLimit,
            Window = window,
            SegmentsPerWindow = segmentsPerWindow,
            QueueLimit = 0,
            AutoReplenishment = true
        });
    }

    /// <summary>How long Redis may take before the local limiter judges the request.</summary>
    public TimeSpan Timeout { get; }

    /// <summary>How long Redis is left alone after a failure.</summary>
    public TimeSpan Cooldown { get; }

    /// <summary>The Redis key of a partition: <c>lari:rl:{policy}:{partition}</c>.</summary>
    public static string KeyOf(string policy, string partitionKey) => $"{KeyPrefix}{policy}:{partitionKey}";

    /// <inheritdoc />
    public override TimeSpan? IdleDuration
        // Not idle while the local limiter still holds permits taken during an outage: dropping it would reset that window.
        => _fallback.IdleDuration is null ? null : _clock.GetElapsedTime(Interlocked.Read(ref _lastUsed));

    /// <inheritdoc />
    public override RateLimiterStatistics? GetStatistics()
    {
        var local = _fallback.GetStatistics();
        return new RateLimiterStatistics
        {
            CurrentAvailablePermits = local?.CurrentAvailablePermits ?? 0,
            CurrentQueuedCount = 0,
            TotalSuccessfulLeases = (local?.TotalSuccessfulLeases ?? 0) + Interlocked.Read(ref _redisAcquired),
            TotalFailedLeases = (local?.TotalFailedLeases ?? 0) + Interlocked.Read(ref _redisRejected)
        };
    }

    /// <inheritdoc />
    protected override RateLimitLease AttemptAcquireCore(int permitCount)
    {
        ThrowIfDisposed();
        Touch();
        // Never a Redis call from a synchronous caller (it would block a thread) and never a count: the middleware asks again
        // through AcquireAsync, which is where Redis answers.
        return NotNowLease.Instance;
    }

    /// <inheritdoc />
    protected override async ValueTask<RateLimitLease> AcquireAsyncCore(int permitCount, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        Touch();
        if (permitCount > _permitLimit)
        {
            // Asking for more than the window can ever hold is a caller error, and the local limiter says so too.
            return _fallback.AttemptAcquire(permitCount);
        }

        if (_circuit.IsOpen)
        {
            return Fallback(permitCount);
        }

        try
        {
            var decision = await _call(permitCount, cancellationToken).WaitAsync(Timeout, _clock, cancellationToken).ConfigureAwait(false);
            _circuit.RecordSuccess();
            if (decision.Acquired)
            {
                Interlocked.Increment(ref _redisAcquired);
            }
            else
            {
                Interlocked.Increment(ref _redisRejected);
            }

            return new RedisLease(decision);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is TimeoutException or RedisException or OperationCanceledException or InvalidOperationException)
        {
            _circuit.RecordFailure(Cooldown, Timeout, exception);
            return Fallback(permitCount);
        }
    }

    private RateLimitLease Fallback(int permitCount)
    {
        RedisDiagnostics.RateLimitFallback.Add(1, new KeyValuePair<string, object?>("policy", _policy));
        return _fallback.AttemptAcquire(permitCount);
    }

    private void Touch() => Interlocked.Exchange(ref _lastUsed, _clock.GetTimestamp());

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

    /// <inheritdoc />
    protected override void Dispose(bool disposing)
    {
        if (disposing && Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _fallback.Dispose();
        }

        base.Dispose(disposing);
    }

    /// <inheritdoc />
    protected override ValueTask DisposeAsyncCore()
    {
        Dispose(true);
        return ValueTask.CompletedTask;
    }

    private static Func<int, CancellationToken, Task<RedisRateLimitDecision>> CreateCall(
        Func<ValueTask<IDatabase>> database, string key, int permitLimit, TimeSpan window, int segmentsPerWindow)
    {
        ArgumentNullException.ThrowIfNull(database);
        RedisKey[] keys = [key];
        var windowMs = (long)window.TotalMilliseconds;
        return async (permits, _) =>
        {
            var redis = await database().ConfigureAwait(false);
            var result = (RedisValue[])(await redis.ScriptEvaluateAsync(
                Script,
                keys,
                [permitLimit, windowMs, segmentsPerWindow, permits]).ConfigureAwait(false))!;
            var acquired = (long)result[0] == 1;
            return new RedisRateLimitDecision(acquired, acquired ? TimeSpan.Zero : TimeSpan.FromMilliseconds((long)result[2]));
        };
    }

    private sealed class NotNowLease : RateLimitLease
    {
        public static readonly NotNowLease Instance = new();

        public override bool IsAcquired => false;

        public override IEnumerable<string> MetadataNames => [];

        public override bool TryGetMetadata(string metadataName, out object? metadata)
        {
            metadata = null;
            return false;
        }
    }

    private sealed class RedisLease(RedisRateLimitDecision decision) : RateLimitLease
    {
        public override bool IsAcquired => decision.Acquired;

        public override IEnumerable<string> MetadataNames => decision.Acquired ? [] : [MetadataName.RetryAfter.Name];

        public override bool TryGetMetadata(string metadataName, out object? metadata)
        {
            if (!decision.Acquired && metadataName == MetadataName.RetryAfter.Name)
            {
                metadata = decision.RetryAfter;
                return true;
            }

            metadata = null;
            return false;
        }
    }
}
