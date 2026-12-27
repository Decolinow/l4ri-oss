using Lari.AI.Core.Identity.Caching;
using Lari.AI.Distribution.Redis.DependencyInjection;
using Lari.AI.Runtime.Identity.Caching;
using Lari.AI.Runtime.Secrets.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Hosting;

/// <summary>
/// Turns the access cache on according to <c>Lari:Access:Cache:Mode</c> (default <c>auto</c>: Redis when <c>ConnectionStrings:Redis</c> is
/// set, otherwise the in-process cache; <c>off</c> disables it). The work is in the packages that own the pieces
/// (<c>AddLariAccessCache</c> in Runtime, <c>AddLariRedisAccessCacheBackend</c> in the Redis project); this method only reads the
/// host's configuration and calls them in order.
/// </summary>
public static class ApiAccessCacheExtensions
{
    /// <summary>
    /// Registers the cache of the effective access. Call it once, after the persistence provider registered the stores it wraps.
    /// In the in-process mode it also registers a hosted service that logs, once at start, that the cache does not reach other
    /// instances (and says so more strongly when <c>Lari:Deployment:MultiReplica</c> is true).
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configuration">The host configuration (<c>Lari:Access:Cache:*</c>, <c>ConnectionStrings:Redis</c>, <c>Lari:Deployment:MultiReplica</c>).</param>
    /// <returns>The same service collection.</returns>
    /// <exception cref="InvalidOperationException">A <c>Lari:Access:Cache:*</c> value is not valid.</exception>
    public static IServiceCollection AddLariApiAccessCache(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        var options = configuration.GetLariAccessCacheOptions();
        var redis = configuration.GetConnectionString("Redis");
        var mode = options.Resolve(hasRedis: !string.IsNullOrWhiteSpace(redis));
        if (mode == AccessCacheMode.Redis)
        {
            services.AddLariRedisAccessCacheBackend(redis!, options);
        }

        services.AddLariAccessCache(options, mode, configuration[AccessCacheServiceExtensions.SecretConfigurationKey], AesEncryptionService.ReadPreviousKeys(configuration));
        if (mode == AccessCacheMode.Process && options.L1Ttl > TimeSpan.Zero)
        {
            var declaredReplicated = ReplicatedModeOptions.FromConfiguration(configuration).MultiReplica;
            services.AddSingleton<IHostedService>(provider =>
                new ProcessAccessCacheWarning(provider.GetRequiredService<ILoggerFactory>().CreateLogger<ProcessAccessCacheWarning>(), options.L1Ttl, declaredReplicated));
        }

        return services;
    }
}

/// <summary>Logs, once at start, that the in-process access cache does not reach other instances (see <see cref="AccessCacheCoordinator.ProcessModeNoteFor"/>).</summary>
internal sealed class ProcessAccessCacheWarning(ILogger logger, TimeSpan l1Ttl, bool declaredReplicated) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (declaredReplicated)
        {
            logger.LogWarning(
                "{Key} is true but the access cache is in-process (no Redis): a revoked access can live on another instance for up to {Seconds} s. Configure Redis or set Lari:Access:Cache:Mode to off.",
                ReplicatedModeOptions.MultiReplicaKey,
                l1Ttl.TotalSeconds);
        }
        else
        {
            logger.LogWarning(
                "The access cache is in-process (no ConnectionStrings:Redis). It is correct on a single instance; with several instances a revoked access can live on the others for up to {Seconds} s. Configure Redis, or set Lari:Access:Cache:Mode to off.",
                l1Ttl.TotalSeconds);
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
