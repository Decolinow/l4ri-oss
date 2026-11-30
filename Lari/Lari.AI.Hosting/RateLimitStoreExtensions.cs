using System.Threading.RateLimiting;
using Lari.AI.Distribution.Redis.RateLimiting;
using Lari.AI.Extensions.Web;
using Lari.AI.Extensions.Web.RateLimiting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using StackExchange.Redis;

namespace Lari.AI.Hosting;

/// <summary>
/// <c>Lari:RateLimiting:Store</c>: <c>process</c> (the default) keeps the rate-limit windows in each process, so with several replicas every
/// replica admits the full limit; <c>redis</c> keeps them in Redis through <see cref="RedisSlidingWindowRateLimiter"/>, so the limit holds
/// across replicas. It is optional even in replicated mode: a request then costs one Redis round trip.
/// </summary>
public static class RateLimitStoreExtensions
{
    /// <summary>Configuration key of the store selector.</summary>
    public const string StoreKey = "Lari:RateLimiting:Store";

    /// <summary>
    /// Registers the Redis limiter factory when <c>Lari:RateLimiting:Store=redis</c> (and nothing otherwise). Without
    /// <c>ConnectionStrings:Redis</c> the start fails naming both keys.
    /// </summary>
    public static IServiceCollection AddLariApiRateLimitStore(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        var limits = LariRateLimitingOptions.FromConfiguration(configuration);
        if (limits.Store != LariRateLimitingOptions.RedisStore)
        {
            return services;
        }

        if (string.IsNullOrWhiteSpace(configuration.GetConnectionString("Redis")))
        {
            throw new InvalidOperationException(
                $"{StoreKey} is 'redis' but ConnectionStrings:Redis is not configured: set ConnectionStrings:Redis, or set {StoreKey} to 'process'.");
        }

        // The connection is the one the host shares for the locks (registered because ConnectionStrings:Redis is set). It is resolved on
        // the first limited request, inside the limiter's timeout and failure handling, so a Redis that is down never fails a request.
        services.TryAddSingleton<ILariRateLimiterFactory>(provider => new RedisRateLimiterFactory(
            provider, provider.GetService<TimeProvider>()));
        return services;
    }
}

/// <summary>
/// Builds the Redis limiter of a partition (<c>lari:rl:{policy}:{partition}</c>). All limiters of the host share one circuit, so after
/// Redis fails no limiter asks it again for a moment. The multiplexer is resolved on first use, off the request thread (creating a
/// connection to a Redis that is down can block for the connect timeout), and is then reused.
/// </summary>
internal sealed class RedisRateLimiterFactory(IServiceProvider services, TimeProvider? clock = null) : ILariRateLimiterFactory
{
    private readonly RedisRateLimiterCircuit _circuit = new(clock);
    private IConnectionMultiplexer? _redis;

    public RateLimiter Create(string policyName, string partitionKey, int permitLimit, TimeSpan window, int segmentsPerWindow)
        => new RedisSlidingWindowRateLimiter(
            Database, policyName, partitionKey, permitLimit, window, segmentsPerWindow, clock: clock, circuit: _circuit);

    private ValueTask<IDatabase> Database()
        => _redis is { } connected
            ? ValueTask.FromResult(connected.GetDatabase())
            : new ValueTask<IDatabase>(Task.Run(() =>
            {
                var redis = services.GetRequiredService<IConnectionMultiplexer>();
                _redis = redis;
                return redis.GetDatabase();
            }));
}
