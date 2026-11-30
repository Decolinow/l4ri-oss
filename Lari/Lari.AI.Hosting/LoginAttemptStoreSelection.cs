using Lari.AI.Core.Identity.Ports;
using Lari.AI.Distribution.Redis.DependencyInjection;
using Lari.AI.Distribution.Redis.Identity;
using Microsoft.Extensions.DependencyInjection;

namespace Lari.AI.Hosting;

/// <summary>
/// Chooses the failed-login counter of the host. Without Redis the counter is the one the provider registered (MongoDB,
/// PostgreSQL or in memory). With <c>ConnectionStrings:Redis</c> the Redis counter wins for every provider and the
/// provider's counter becomes its fallback (<see cref="RedisFirstLoginAttemptStore"/>).
/// </summary>
/// <remarks>
/// Registration order is the hazard of a plain <c>AddSingleton</c>: the last <see cref="ILoginAttemptStore"/> registration
/// wins, so whichever of the provider and Redis registered later would silently replace the other. The selection is
/// therefore explicit and runs once, after the provider and the in-memory defaults have registered: it moves the
/// provider's registration to a keyed slot (<see cref="DurableKey"/>) and registers the Redis-first store as the one
/// <see cref="ILoginAttemptStore"/>. Nothing else registers that port in this host.
/// </remarks>
public static class LoginAttemptStoreSelection
{
    /// <summary>The service key under which the provider's counter is kept as the fallback of the Redis counter.</summary>
    public const string DurableKey = "lari.login-attempts.durable";

    /// <summary>
    /// Makes the Redis counter win, with the provider's counter as the fallback. Call once, after the provider registered;
    /// a second call is a no-op.
    /// </summary>
    /// <param name="services">The service collection that already holds the provider's <see cref="ILoginAttemptStore"/>.</param>
    /// <param name="redisConnectionString">The Redis connection string of the failed-login counter.</param>
    /// <returns>The same service collection.</returns>
    /// <exception cref="InvalidOperationException">No <see cref="ILoginAttemptStore"/> was registered to fall back to.</exception>
    public static IServiceCollection UseRedisFirstLoginAttemptStore(this IServiceCollection services, string redisConnectionString)
    {
        ArgumentNullException.ThrowIfNull(services);

        if (services.Any(d => d.IsKeyedService && Equals(d.ServiceKey, DurableKey)))
        {
            return services;
        }

        var durable = services.LastOrDefault(d => d.ServiceType == typeof(ILoginAttemptStore) && !d.IsKeyedService)
            ?? throw new InvalidOperationException(
                "The Redis failed-login counter needs a durable counter to fall back to: register the persistence "
                + "provider's ILoginAttemptStore (or the in-memory default) before UseRedisFirstLoginAttemptStore.");

        for (var index = services.Count - 1; index >= 0; index--)
        {
            if (services[index].ServiceType == typeof(ILoginAttemptStore) && !services[index].IsKeyedService)
            {
                services.RemoveAt(index);
            }
        }

        services.Add(AsKeyed(durable));
        services.AddLariRedisLoginAttemptStore(redisConnectionString);
        // The Redis counter (and with it the connection) is resolved on use, so Redis being down at start changes nothing here.
        services.AddSingleton<ILoginAttemptStore>(provider => new RedisFirstLoginAttemptStore(
            () => provider.GetRequiredService<RedisLoginAttemptStore>(),
            provider.GetRequiredKeyedService<ILoginAttemptStore>(DurableKey)));
        return services;
    }

    private static ServiceDescriptor AsKeyed(ServiceDescriptor original)
    {
        if (original.ImplementationInstance is { } instance)
        {
            return ServiceDescriptor.KeyedSingleton(typeof(ILoginAttemptStore), DurableKey, instance);
        }

        if (original.ImplementationFactory is { } factory)
        {
            return new ServiceDescriptor(typeof(ILoginAttemptStore), DurableKey, (provider, _) => factory(provider), original.Lifetime);
        }

        return new ServiceDescriptor(typeof(ILoginAttemptStore), DurableKey, original.ImplementationType!, original.Lifetime);
    }
}
