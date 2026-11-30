using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Distribution.Redis.Billing;
using Lari.AI.Distribution.Redis.DependencyInjection;
using Lari.AI.Runtime.Billing.Application;
using Lari.AI.Runtime.Billing.Infrastructure.InMemory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Hosting;

/// <summary>
/// Chooses where the budget holds of calls in flight live (<c>Lari:Billing:Holds:Mode</c>): the holds of this process (<c>local</c>), the atomic
/// hold store of the durable provider (<c>durable</c>), or that store behind a Redis layer (<c>redis</c>). Call it once, after the persistence
/// provider and <c>AddLariCoreBillingServices</c> registered: it moves the provider's store (or the in-memory default) to a keyed slot and
/// registers the outermost <see cref="FailoverBudgetReservationStore"/> as the one <see cref="IBudgetReservationStore"/>, which takes the hold in
/// the process and counts it when the shared store does not answer.
/// </summary>
public static class BudgetHoldSelection
{
    /// <summary>The service key under which the shared (durable or Redis-fronted) hold store is kept behind the failover wrapper.</summary>
    public const string SharedKey = "lari.budget-holds.shared";

    /// <summary>Applies the selection described on the class; a second call changes nothing.</summary>
    public static IServiceCollection AddLariApiBudgetHolds(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        if (services.Any(descriptor => descriptor.IsKeyedService && Equals(descriptor.ServiceKey, SharedKey)))
        {
            return services;
        }

        var options = BudgetHoldOptions.FromConfiguration(configuration);
        var provider = CoreApiPersistenceSelection.ResolveProvider(configuration);
        var hasDurable = provider is CoreApiPersistence.Mongo or CoreApiPersistence.PostgreSql;
        var hasRedis = !string.IsNullOrWhiteSpace(configuration.GetConnectionString("Redis"));
        var mode = options.Resolve(hasDurable, hasRedis);

        services.AddSingleton(options);
        services.AddSingleton(new BudgetHoldStoreSettings(options.MaxPerTenant));

        var registered = services.LastOrDefault(descriptor => descriptor.ServiceType == typeof(IBudgetReservationStore) && !descriptor.IsKeyedService);
        for (var index = services.Count - 1; index >= 0; index--)
        {
            if (services[index].ServiceType == typeof(IBudgetReservationStore) && !services[index].IsKeyedService)
            {
                services.RemoveAt(index);
            }
        }

        if (mode == BudgetHoldStoreMode.Local || registered is null)
        {
            services.AddSingleton<IBudgetReservationStore>(sp =>
                new InMemoryBudgetReservationStore(sp.GetService<TimeProvider>(), options.MaxPerTenant));
            return services;
        }

        if (mode == BudgetHoldStoreMode.Redis)
        {
            // The durable store keeps the recovery record behind the Redis layer, which serves the hot path.
            services.Add(AsKeyed(registered, LariRedisBudgetHoldExtensions.DurableKey));
            services.AddLariRedisBudgetHoldLayer(configuration.GetConnectionString("Redis")!, layer =>
            {
                layer.StoreTimeout = options.StoreTimeout;
                layer.FlushInterval = options.RedisFlushInterval;
                layer.ReconcileInterval = options.ReconcileInterval;
                layer.MaxPerTenant = options.MaxPerTenant;
            });
            services.AddKeyedSingleton<IBudgetReservationStore>(SharedKey, (sp, _) => sp.GetRequiredService<RedisFrontedBudgetReservationStore>());
        }
        else
        {
            services.Add(AsKeyed(registered, SharedKey));
        }

        services.AddSingleton<IBudgetReservationStore>(sp => new FailoverBudgetReservationStore(
            sp.GetRequiredKeyedService<IBudgetReservationStore>(SharedKey),
            new InMemoryBudgetReservationStore(sp.GetService<TimeProvider>(), options.MaxPerTenant),
            sp.GetService<ILogger<FailoverBudgetReservationStore>>()));
        return services;
    }

    private static ServiceDescriptor AsKeyed(ServiceDescriptor original, string key)
    {
        if (original.ImplementationInstance is { } instance)
        {
            return ServiceDescriptor.KeyedSingleton(typeof(IBudgetReservationStore), key, instance);
        }

        if (original.ImplementationFactory is { } factory)
        {
            return new ServiceDescriptor(typeof(IBudgetReservationStore), key, (provider, _) => factory(provider), original.Lifetime);
        }

        return new ServiceDescriptor(typeof(IBudgetReservationStore), key, original.ImplementationType!, original.Lifetime);
    }
}
