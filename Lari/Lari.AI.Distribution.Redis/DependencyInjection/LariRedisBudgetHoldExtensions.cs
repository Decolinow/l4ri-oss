using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Shared.Concurrency;
using Lari.AI.Distribution.Redis.Billing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;

namespace Lari.AI.Distribution.Redis.DependencyInjection;

/// <summary>Registration of the Redis layer in front of the budget hold store.</summary>
public static class LariRedisBudgetHoldExtensions
{
    /// <summary>
    /// The service key under which the host keeps the durable hold store (MongoDB or PostgreSQL) that the Redis layer mirrors to, falls back to and
    /// rebuilds from. Register it before <see cref="AddLariRedisBudgetHoldLayer"/>.
    /// </summary>
    public const string DurableKey = "lari.budget-holds.durable";

    /// <summary>
    /// Registers <see cref="RedisFrontedBudgetReservationStore"/> (resolve it as a service of its own: the host decides which port registration it
    /// serves), its write-behind mirror and its reconciler. The shared connection is registered with <c>TryAddSingleton</c>.
    /// </summary>
    public static IServiceCollection AddLariRedisBudgetHoldLayer(
        this IServiceCollection services,
        string connectionString,
        Action<RedisBudgetHoldLayerOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        services.TryAddSingleton<IConnectionMultiplexer>(_ => ConnectionMultiplexer.Connect(connectionString));

        var options = new RedisBudgetHoldLayerOptions();
        configure?.Invoke(options);
        services.AddSingleton(options);
        services.TryAddSingleton<IBudgetHoldMetrics>(_ => IBudgetHoldMetrics.None);
        services.AddSingleton(provider => new BudgetHoldMirrorQueue(
            provider.GetRequiredService<RedisBudgetHoldLayerOptions>(), provider.GetRequiredService<IBudgetHoldMetrics>()));
        services.AddSingleton(provider => new RedisFrontedBudgetReservationStore(
            () => provider.GetRequiredService<IConnectionMultiplexer>(),
            provider.GetRequiredKeyedService<IBudgetReservationStore>(DurableKey),
            provider.GetRequiredService<BudgetHoldMirrorQueue>(),
            provider.GetRequiredService<RedisBudgetHoldLayerOptions>(),
            Locks(provider),
            provider.GetRequiredService<IBudgetHoldMetrics>(),
            provider.GetService<ILogger<RedisFrontedBudgetReservationStore>>(),
            provider.GetService<TimeProvider>()));
        services.AddSingleton<IHostedService>(provider => new BudgetHoldMirrorService(
            provider.GetRequiredService<BudgetHoldMirrorQueue>(),
            provider.GetRequiredKeyedService<IBudgetReservationStore>(DurableKey),
            provider.GetRequiredService<RedisBudgetHoldLayerOptions>(),
            provider.GetRequiredService<IBudgetHoldMetrics>(),
            provider.GetService<ILogger<BudgetHoldMirrorService>>()));
        services.AddSingleton<IHostedService>(provider => new BudgetHoldReconciler(
            provider.GetRequiredService<RedisFrontedBudgetReservationStore>(),
            provider.GetRequiredKeyedService<IBudgetReservationStore>(DurableKey),
            provider.GetRequiredService<BudgetHoldMirrorQueue>(),
            provider.GetRequiredService<RedisBudgetHoldLayerOptions>(),
            Locks(provider),
            provider.GetRequiredService<IBudgetHoldMetrics>(),
            provider.GetService<ILogger<BudgetHoldReconciler>>(),
            provider.GetService<TimeProvider>()));
        return services;
    }

    // The lock service opens the Redis connection when it is built: it is resolved when a lock is first needed, inside the guarded calls of the layer,
    // so a Redis that is down at start changes nothing here.
    private static IDistributedLockService? Locks(IServiceProvider provider)
        => provider.GetService<IServiceProviderIsService>()?.IsService(typeof(IDistributedLockService)) == true
            ? new LazyLockService(() => provider.GetRequiredService<IDistributedLockService>())
            : null;

    private sealed class LazyLockService(Func<IDistributedLockService> resolve) : IDistributedLockService
    {
        public Task<IDistributedLockHandle?> AcquireLockAsync(string resourceKey, TimeSpan? expiry = null, CancellationToken cancellationToken = default)
            => resolve().AcquireLockAsync(resourceKey, expiry, cancellationToken);
    }
}
