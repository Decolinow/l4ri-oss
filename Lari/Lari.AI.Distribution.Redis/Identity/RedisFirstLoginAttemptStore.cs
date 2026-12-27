using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Distribution.Redis.Monitoring;
using StackExchange.Redis;

namespace Lari.AI.Distribution.Redis.Identity;

/// <summary>
/// The failed-login counter of a host that has Redis: reads and writes go to the Redis counter (the hot path of a
/// brute-force attack must not hit the database); when Redis raises a <see cref="RedisException"/> or times out, the call
/// goes to the durable counter of the provider and <c>lari.login_attempts.fallback</c> is counted. The durable store is a
/// constructor argument so this project does not reference a persistence project.
/// </summary>
/// <remarks>
/// A lockout counter is ephemeral by design: counts written while Redis was down live in the durable store and are not
/// copied back, so at worst a lockout window starts over (the host reports the area as durable for that reason).
/// </remarks>
public sealed class RedisFirstLoginAttemptStore : ILoginAttemptStore
{
    private readonly Func<ILoginAttemptStore> _redis;
    private readonly ILoginAttemptStore _durable;

    /// <summary>Creates the store over an already built Redis counter.</summary>
    /// <param name="redis">The Redis counter; a null value throws <see cref="ArgumentNullException"/> when it is first used.</param>
    /// <param name="durable">The durable counter used when Redis fails.</param>
    public RedisFirstLoginAttemptStore(ILoginAttemptStore redis, ILoginAttemptStore durable)
        : this(() => redis ?? throw new ArgumentNullException(nameof(redis)), durable)
    {
    }

    /// <summary>
    /// The Redis counter is resolved on use, inside the guarded call: a Redis that is down when the host starts (the connection is
    /// opened when the counter is first built) must not stop the start or the sign-in, which falls back to the durable counter.
    /// </summary>
    public RedisFirstLoginAttemptStore(Func<ILoginAttemptStore> redis, ILoginAttemptStore durable)
    {
        ArgumentNullException.ThrowIfNull(redis);
        ArgumentNullException.ThrowIfNull(durable);
        _redis = redis;
        _durable = durable;
    }

    /// <inheritdoc/>
    /// <remarks>Served by the Redis counter; a <see cref="RedisException"/> or timeout (not the caller's cancellation) falls back to the durable counter and is counted.</remarks>
    public async ValueTask<LoginAttemptState?> GetAsync(string key, CancellationToken cancellationToken = default)
    {
        try
        {
            return await _redis().GetAsync(key, cancellationToken);
        }
        catch (Exception exception) when (IsRedisFailure(exception, cancellationToken))
        {
            RedisDiagnostics.LoginAttemptsFallback.Add(1, new KeyValuePair<string, object?>("operation", "get"));
            return await _durable.GetAsync(key, cancellationToken);
        }
    }

    /// <inheritdoc/>
    /// <remarks>Same fallback as <see cref="GetAsync"/>.</remarks>
    public async ValueTask SetAsync(string key, LoginAttemptState state, CancellationToken cancellationToken = default)
    {
        try
        {
            await _redis().SetAsync(key, state, cancellationToken);
        }
        catch (Exception exception) when (IsRedisFailure(exception, cancellationToken))
        {
            RedisDiagnostics.LoginAttemptsFallback.Add(1, new KeyValuePair<string, object?>("operation", "set"));
            await _durable.SetAsync(key, state, cancellationToken);
        }
    }

    /// <inheritdoc/>
    /// <remarks>Same fallback as <see cref="GetAsync"/>.</remarks>
    public async ValueTask<LoginAttemptIncrement> IncrementAsync(
        string key,
        int maxAttempts,
        TimeSpan lockoutDuration,
        CancellationToken cancellationToken = default)
    {
        try
        {
            return await _redis().IncrementAsync(key, maxAttempts, lockoutDuration, cancellationToken);
        }
        catch (Exception exception) when (IsRedisFailure(exception, cancellationToken))
        {
            RedisDiagnostics.LoginAttemptsFallback.Add(1, new KeyValuePair<string, object?>("operation", "increment"));
            return await _durable.IncrementAsync(key, maxAttempts, lockoutDuration, cancellationToken);
        }
    }

    /// <inheritdoc/>
    /// <remarks>Same fallback as <see cref="GetAsync"/>.</remarks>
    public async ValueTask ResetAsync(string key, CancellationToken cancellationToken = default)
    {
        try
        {
            await _redis().ResetAsync(key, cancellationToken);
        }
        catch (Exception exception) when (IsRedisFailure(exception, cancellationToken))
        {
            RedisDiagnostics.LoginAttemptsFallback.Add(1, new KeyValuePair<string, object?>("operation", "reset"));
            await _durable.ResetAsync(key, cancellationToken);
        }
    }

    // The caller's own cancellation is not a Redis failure.
    private static bool IsRedisFailure(Exception exception, CancellationToken cancellationToken)
        => !cancellationToken.IsCancellationRequested
            && exception is RedisException or TimeoutException;
}
