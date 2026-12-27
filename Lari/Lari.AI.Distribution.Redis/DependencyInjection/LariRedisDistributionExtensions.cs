using Lari.AI.Core.Conversations.Ports;
using Lari.AI.Core.Identity.Caching;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Core.Shared.Concurrency;
using Lari.AI.Core.Skills.Ports;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Distribution.Redis.Claims;
using Lari.AI.Distribution.Redis.Conversations;
using Lari.AI.Distribution.Redis.Identity;
using Lari.AI.Distribution.Redis.Locks;
using Lari.AI.Distribution.Redis.Monitoring;
using Lari.AI.Distribution.Redis.RateLimiting;
using Lari.AI.Distribution.Redis.Runs;
using Lari.AI.Distribution.Redis.Skills;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;

namespace Lari.AI.Distribution.Redis.DependencyInjection;

/// <summary>
/// Redis as coordination, never as persistence: distributed locks, run cancellation flags, the run event bus, run step
/// idempotency, the claim replay store, skill activation and the failed-login counter. Each <c>AddLariRedisXxx</c> method is
/// independently callable and shares one <see cref="IConnectionMultiplexer"/> (registered with <c>TryAddSingleton</c>), so
/// calling several of them against one <see cref="IServiceCollection"/> opens a single connection.
/// </summary>
public static class LariRedisDistributionExtensions
{
    /// <summary>
    /// What a host always wants when Redis is configured: the distributed lock service, the run cancellation store and the tool call
    /// limiter (so the per-minute and concurrency limits of a tool hold across replicas), without module descriptors (the host
    /// describes Redis itself).
    /// </summary>
    public static IServiceCollection AddLariRedisDistribution(
        this IServiceCollection services,
        string connectionString,
        Action<RedisEventBusOptions>? configure = null)
    {
        EnsureRedisConnection(services, connectionString);
        AddEventBusOptions(services, configure);
        AddMemoryProbe(services);
        services.AddSingleton<IDistributedLockService, RedisDistributedLockService>();
        services.AddSingleton<IRunCancellationStore, RedisRunCancellationStore>();
        AddToolCallLimiter(services, null);
        AddSessionProgressStore(services);
        return services;
    }

    /// <summary>
    /// Registers the Redis shared job progress of conversations (<see cref="ISessionProgressStore"/>): a client that reconnects to another
    /// replica still sees the jobs the first one reported. The entries are ephemeral and expire with the progress they describe. Replaces
    /// any earlier registration of the port.
    /// </summary>
    public static IServiceCollection AddLariRedisSessionProgressStore(this IServiceCollection services, string connectionString)
    {
        EnsureRedisConnection(services, connectionString);
        AddSessionProgressStore(services);
        return services;
    }

    private static void AddSessionProgressStore(IServiceCollection services)
    {
        services.RemoveAll<ISessionProgressStore>();
        services.AddSingleton<ISessionProgressStore>(provider => new RedisSessionProgressStore(
            provider.GetRequiredService<IConnectionMultiplexer>(), provider.GetService<TimeProvider>()));
    }

    /// <summary>
    /// Registers the Redis tool call limiter (<see cref="IToolCallLimiter"/>): the per-minute and concurrency limits of a tool count across
    /// every replica instead of per process. While Redis does not answer, calls are judged by an in-process count (the limit is then per
    /// replica). Replaces any earlier registration of the port.
    /// </summary>
    public static IServiceCollection AddLariRedisToolCallLimiter(
        this IServiceCollection services,
        string connectionString,
        Action<RedisToolCallLimiterOptions>? configure = null)
    {
        EnsureRedisConnection(services, connectionString);
        AddToolCallLimiter(services, configure);
        return services;
    }

    private static void AddToolCallLimiter(IServiceCollection services, Action<RedisToolCallLimiterOptions>? configure)
    {
        services.RemoveAll<IToolCallLimiter>();
        services.AddSingleton<IToolCallLimiter>(provider =>
        {
            var options = new RedisToolCallLimiterOptions();
            configure?.Invoke(options);
            return new RedisToolCallLimiter(
                provider.GetRequiredService<IConnectionMultiplexer>(),
                options: options,
                logger: provider.GetService<ILogger<RedisToolCallLimiter>>());
        });
    }

    /// <summary>
    /// Registers the Redis run event bus with its own descriptor (<c>"redis-eventbus"</c>, <see cref="ModuleCategory.EventBus"/>),
    /// so enabling the bus is a decision of its own, apart from the locks.
    /// </summary>
    public static IServiceCollection AddLariRedisEventBus(
        this IServiceCollection services,
        string connectionString,
        Action<RedisEventBusOptions>? configure = null)
    {
        EnsureRedisConnection(services, connectionString);
        AddEventBusOptions(services, configure);
        AddMemoryProbe(services);
        services.AddSingleton<RedisRunEventBus>(provider => new RedisRunEventBus(
            provider.GetRequiredService<IConnectionMultiplexer>(),
            provider.GetRequiredService<IOptions<RedisEventBusOptions>>(),
            provider.GetService<IRedisMemoryPressure>()));
        services.AddSingleton<IRunEventBus>(provider => provider.GetRequiredService<RedisRunEventBus>());
        services.AddSingleton<IRunEventFeed>(provider => provider.GetRequiredService<RedisRunEventBus>());
        services.AddSingleton(new ModuleDescriptor(
            "redis-eventbus", ModuleCategory.EventBus, "Redis Event Bus")
        {
            Parameters = ConnectionStringParameter()
        });

        return services;
    }

    /// <summary>
    /// Registers the Redis event sequence allocator (<see cref="IRunEventSequenceAllocator"/>): the shared counter that every process
    /// publishing on a run's stream draws from. Redis only, by design: a topology with two processes publishing for one run always has
    /// Redis for the distributed lock, so a database allocator would add a round trip to a hot path for a topology that cannot exist.
    /// Replaces any earlier registration of the port.
    /// </summary>
    public static IServiceCollection AddLariRedisSequenceAllocator(
        this IServiceCollection services,
        string connectionString,
        Action<RedisEventBusOptions>? configure = null)
    {
        EnsureRedisConnection(services, connectionString);
        AddEventBusOptions(services, configure);
        services.RemoveAll<IRunEventSequenceAllocator>();
        services.AddSingleton<IRunEventSequenceAllocator, RedisRunEventSequenceAllocator>();
        return services;
    }

    /// <summary>
    /// Registers the Redis distributed lock service with its own descriptor (<c>"redis-lock"</c>, <see cref="ModuleCategory.Cache"/>):
    /// <see cref="IDistributedLockService"/> decides between the distributed and the single-node run orchestrator.
    /// </summary>
    public static IServiceCollection AddLariRedisDistributedLock(this IServiceCollection services, string connectionString)
    {
        EnsureRedisConnection(services, connectionString);
        services.AddSingleton<IDistributedLockService, RedisDistributedLockService>();
        services.AddSingleton(new ModuleDescriptor(
            "redis-lock", ModuleCategory.Cache, "Redis Distributed Lock")
        {
            Parameters = ConnectionStringParameter()
        });

        return services;
    }

    /// <summary>Registers the Redis-backed run cancellation store (flags with a TTL) and the shared Redis connection.</summary>
    public static IServiceCollection AddLariRedisRunCancellationStore(
        this IServiceCollection services,
        string connectionString)
    {
        EnsureRedisConnection(services, connectionString);
        services.AddSingleton<IRunCancellationStore, RedisRunCancellationStore>();
        return services;
    }

    /// <summary>
    /// Registers the Redis-backed run-step idempotency store, so a step cannot run twice on two nodes. Rows expire by
    /// themselves after seven days.
    /// </summary>
    public static IServiceCollection AddLariRedisRunStepStore(
        this IServiceCollection services,
        string connectionString)
    {
        EnsureRedisConnection(services, connectionString);
        services.AddSingleton<IRunStepIdempotencyStore, RedisRunStepIdempotencyStore>();
        return services;
    }

    /// <summary>
    /// Registers the Redis-backed distribution claim replay store, so a signed tenant claim is accepted once
    /// across worker and control-plane replicas and restarts. Keys expire by themselves. Select it with
    /// <c>Modules:distribution-grpc:ClaimReplayStore = shared</c>; when Redis is down, claims are rejected.
    /// </summary>
    public static IServiceCollection AddLariRedisClaimReplayStore(
        this IServiceCollection services,
        string connectionString)
    {
        EnsureRedisConnection(services, connectionString);
        services.AddSingleton<IClaimReplayStore>(provider => new RedisClaimReplayStore(
            provider.GetRequiredService<IConnectionMultiplexer>(), provider.GetService<TimeProvider>()));
        return services;
    }

    /// <summary>Registers the Redis-backed skill activation store (activations with a TTL), replacing any earlier registration.</summary>
    public static IServiceCollection AddLariRedisSkillActivationStore(
        this IServiceCollection services,
        string connectionString)
    {
        EnsureRedisConnection(services, connectionString);
        services.RemoveAll<ISkillActivationStore>();
        services.AddSingleton<ISkillActivationStore, RedisSkillActivationStore>();
        return services;
    }

    /// <summary>
    /// Registers the Redis failed-login counter as the concrete <see cref="RedisLoginAttemptStore"/> (entries with a TTL) and
    /// does not touch <see cref="ILoginAttemptStore"/>: which counter answers for the port is the host's explicit choice
    /// (the community host composes <see cref="RedisFirstLoginAttemptStore"/> so the order of registrations cannot decide).
    /// A lockout counter is ephemeral by design.
    /// </summary>
    public static IServiceCollection AddLariRedisLoginAttemptStore(
        this IServiceCollection services,
        string connectionString)
    {
        EnsureRedisConnection(services, connectionString);
        services.TryAddSingleton<RedisLoginAttemptStore>();
        return services;
    }

    /// <summary>
    /// Registers the Redis shared layer of the access cache (<see cref="IAccessCacheBackend"/> as <see cref="RedisAccessCacheBackend"/>) and
    /// the hosted subscriber that delivers the invalidations other replicas announce. It does not turn the cache on: the host's
    /// <c>AddLariAccessCache</c> (Runtime) does, which also needs <paramref name="options"/>. Replaces an earlier registration of the port.
    /// The connection is resolved on first use, so a Redis that is down at start changes nothing.
    /// </summary>
    public static IServiceCollection AddLariRedisAccessCacheBackend(
        this IServiceCollection services,
        string connectionString,
        AccessCacheOptions options)
    {
        EnsureRedisConnection(services, connectionString);
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        AddMemoryProbe(services);
        services.RemoveAll<IAccessCacheBackend>();
        services.RemoveAll<RedisAccessCacheBackend>();
        services.AddSingleton<RedisAccessCacheBackend>(provider => new RedisAccessCacheBackend(
            () => provider.GetRequiredService<IConnectionMultiplexer>(),
            options,
            provider.GetService<IRedisMemoryPressure>()));
        services.AddSingleton<IAccessCacheBackend>(provider => provider.GetRequiredService<RedisAccessCacheBackend>());
        services.AddSingleton<IHostedService>(provider => new RedisAccessInvalidationSubscriber(
            provider.GetRequiredService<RedisAccessCacheBackend>(),
            provider.GetService<ILogger<RedisAccessInvalidationSubscriber>>()));
        return services;
    }

    // The bounds of the bus and of the lock epoch counters, validated when the host registers them (so a wrong value stops the start
    // and names every problem). The last registration wins: the host's configure delegate replaces the defaults of an earlier call.
    private static void AddEventBusOptions(IServiceCollection services, Action<RedisEventBusOptions>? configure)
    {
        if (configure is null && services.Any(d => d.ServiceType == typeof(IOptions<RedisEventBusOptions>)))
        {
            return;
        }

        var options = new RedisEventBusOptions();
        configure?.Invoke(options);
        options.Validate();
        services.RemoveAll<IOptions<RedisEventBusOptions>>();
        services.AddSingleton<IOptions<RedisEventBusOptions>>(Options.Create(options));
    }

    // The probe reads Redis memory and the feed lag, feeds the gauges and tells the bus when to shed. One per host: the first call registers it.
    private static void AddMemoryProbe(IServiceCollection services)
    {
        if (services.Any(descriptor => descriptor.ServiceType == typeof(RedisMemoryProbe)))
        {
            return;
        }

        services.AddSingleton<RedisMemoryProbe>(provider => new RedisMemoryProbe(
            () => provider.GetRequiredService<IConnectionMultiplexer>(),
            provider.GetService<IOptions<RedisEventBusOptions>>(),
            provider.GetService<ILogger<RedisMemoryProbe>>()));
        services.AddSingleton<IRedisMemoryPressure>(provider => provider.GetRequiredService<RedisMemoryProbe>());
        services.AddSingleton<IHostedService>(provider => provider.GetRequiredService<RedisMemoryProbe>());
    }

    private static void EnsureRedisConnection(IServiceCollection services, string connectionString)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        services.TryAddSingleton<IConnectionMultiplexer>(_ => ConnectionMultiplexer.Connect(connectionString));
    }

    // Declared for admin-UI visibility: IsReadOnly because Redis is established once at host startup from
    // ConnectionStrings:Redis and shared by every tenant; there is no tenant-specific value to resolve.
    private static IReadOnlyList<ModuleParameterDefinition> ConnectionStringParameter() =>
    [
        new ModuleParameterDefinition(
            "ConnectionString", "Connection String",
            "Redis connection string this host was started with.",
            IsRequired: true, IsSecret: true, DefaultValue: null)
        { IsReadOnly = true }
    ];
}
