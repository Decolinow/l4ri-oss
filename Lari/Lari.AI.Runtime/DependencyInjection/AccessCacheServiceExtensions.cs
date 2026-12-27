using Lari.AI.Core.Identity.Caching;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Runtime.Identity.Authorization;
using Lari.AI.Runtime.Identity.Caching;
using Lari.AI.Runtime.Secrets.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Composes the access cache (design section 10): a caching <see cref="IEffectiveAccessResolver"/> over the store-backed one, a real
/// <see cref="IAccessInvalidator"/>, and invalidating decorators around the membership, account and access profile stores.
/// </summary>
public static class AccessCacheServiceExtensions
{
    /// <summary>The service key under which the provider's store is kept behind its invalidating decorator.</summary>
    public const string InnerStoreKey = "lari.access-cache.inner";

    /// <summary>The configuration key of the secret the cache's integrity key is derived from (the host's secret-encryption key).</summary>
    public const string SecretConfigurationKey = "LARI_ENCRYPTION_KEY";

    /// <summary>Reads <c>Lari:Access:Cache</c> (every key optional, every value validated).</summary>
    public static AccessCacheOptions GetLariAccessCacheOptions(this IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var options = new AccessCacheOptions();
        var section = configuration.GetSection(AccessCacheOptions.SectionName);
        if (section.GetValue<string?>("Mode") is { Length: > 0 } mode)
        {
            if (!Enum.TryParse<AccessCacheMode>(mode.Trim(), ignoreCase: true, out var parsed) || !Enum.IsDefined(parsed))
            {
                throw new InvalidOperationException(
                    $"{AccessCacheOptions.SectionName}:Mode is '{mode}'. Allowed values: auto, off, process, redis.");
            }

            options.Mode = parsed;
        }

        options.L2TtlSeconds = section.GetValue("L2TtlSeconds", options.L2TtlSeconds);
        options.L1TtlSeconds = section.GetValue("L1TtlSeconds", options.L1TtlSeconds);
        options.L1MaxEntries = section.GetValue("L1MaxEntries", options.L1MaxEntries);
        options.RedisTimeoutMilliseconds = section.GetValue("RedisTimeoutMilliseconds", options.RedisTimeoutMilliseconds);
        options.CircuitOpenSeconds = section.GetValue("CircuitOpenSeconds", options.CircuitOpenSeconds);
        options.Strict = section.GetValue("Strict", options.Strict);
        options.Validate();
        return options;
    }

    /// <summary>
    /// Turns the access cache on for the resolved <paramref name="mode"/> (<see cref="AccessCacheMode.Off"/> registers nothing). Call it once,
    /// after the persistence provider registered its stores and after <see cref="AccessProfileServiceExtensions.AddLariAccessProfiles"/>: it
    /// replaces the resolver and the invalidator registrations and wraps the three stores. In <see cref="AccessCacheMode.Redis"/> an
    /// <see cref="IAccessCacheBackend"/> must be registered first (<c>AddLariRedisAccessCacheBackend</c>) and
    /// <paramref name="secret"/> (the host's <c>LARI_ENCRYPTION_KEY</c>) is required: the cached values are authenticated with a key derived
    /// from it. <paramref name="previousSecrets"/> (the host's <c>LARI_ENCRYPTION_PREVIOUS_KEYS</c>; read from the configuration when
    /// omitted) are retired secrets whose values are still accepted, so a rotation of the key does not read as tampering. Idempotent.
    /// </summary>
    public static IServiceCollection AddLariAccessCache(
        this IServiceCollection services,
        AccessCacheOptions options,
        AccessCacheMode mode,
        string? secret = null,
        IEnumerable<string>? previousSecrets = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(options);
        if (mode == AccessCacheMode.Auto)
        {
            throw new ArgumentException("Resolve the mode first (AccessCacheOptions.Resolve).", nameof(mode));
        }

        options.Validate();
        if (mode == AccessCacheMode.Off || services.Any(d => d.IsKeyedService && Equals(d.ServiceKey, InnerStoreKey)))
        {
            return services;
        }

        if (mode == AccessCacheMode.Redis)
        {
            if (!services.Any(d => d.ServiceType == typeof(IAccessCacheBackend)))
            {
                throw new InvalidOperationException(
                    "Lari:Access:Cache:Mode is 'redis' but no IAccessCacheBackend is registered: call AddLariRedisAccessCacheBackend first.");
            }
        }
        else
        {
            services.RemoveAll<IAccessCacheBackend>();
            services.AddSingleton<IAccessCacheBackend, ProcessAccessCacheBackend>();
        }

        services.AddSingleton(options);
        services.AddSingleton(provider => new AccessCacheCoordinator(
            options,
            mode,
            provider.GetRequiredService<IAccessCacheBackend>(),
            () => new AccessCacheValueCodec(CodecKey(provider), PreviousCodecKeys(provider)),
            provider.GetService<TimeProvider>(),
            provider.GetService<ILoggerFactory>()?.CreateLogger<AccessCacheCoordinator>()));
        services.AddSingleton<IAccessChangeNotifier>(provider => provider.GetRequiredService<AccessCacheCoordinator>());

        services.RemoveAll<IAccessInvalidator>();
        services.AddSingleton<IAccessInvalidator>(provider => new CachingAccessInvalidator(provider.GetRequiredService<AccessCacheCoordinator>()));

        // The resolver reads through the (decorated) stores, so its reads and the decorators' writes share one pipeline.
        services.RemoveAll<IEffectiveAccessResolver>();
        services.AddSingleton<IEffectiveAccessResolver>(provider => new CachingEffectiveAccessResolver(
            new StoreEffectiveAccessResolver(
                provider.GetService<IUserAccessStore>(),
                provider.GetService<ITenantMembershipStore>(),
                provider.GetService<IAccessProfileStore>()),
            provider.GetRequiredService<AccessCacheCoordinator>(),
            provider.GetService<ILoggerFactory>()?.CreateLogger<CachingEffectiveAccessResolver>()));

        Decorate<ITenantMembershipStore>(services, (inner, invalidator) => new InvalidatingTenantMembershipStore(inner, invalidator));
        Decorate<IUserAccessStore>(services, (inner, invalidator) => new InvalidatingUserAccessStore(inner, invalidator));
        Decorate<IAccessProfileStore>(services, (inner, invalidator) => new InvalidatingAccessProfileStore(inner, invalidator));
        return services;

        // The key only authenticates values that leave the process; a process-only cache has none, so a fresh random key is enough.
        // In Redis mode the secret is resolved when the cache is first built (a host without LARI_ENCRYPTION_KEY does not start anyway).
        byte[] CodecKey(IServiceProvider provider)
        {
            if (mode != AccessCacheMode.Redis)
            {
                return System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
            }

            var value = secret ?? provider.GetService<IConfiguration>()?[SecretConfigurationKey];
            return string.IsNullOrWhiteSpace(value)
                ? throw new InvalidOperationException($"The Redis access cache authenticates its values with a key derived from {SecretConfigurationKey}, which is not configured.")
                : AccessCacheValueCodec.DeriveKey(value);
        }

        // A process-only cache has no value that outlives the process, so only the Redis mode has anything to keep readable.
        IEnumerable<byte[]> PreviousCodecKeys(IServiceProvider provider)
        {
            if (mode != AccessCacheMode.Redis)
            {
                return [];
            }

            var previous = previousSecrets
                ?? (provider.GetService<IConfiguration>() is { } configuration ? AesEncryptionService.ReadPreviousKeys(configuration) : []);
            return previous.Where(value => !string.IsNullOrWhiteSpace(value)).Select(AccessCacheValueCodec.DeriveKey).ToArray();
        }
    }

    // Moves the registered store of the port to a keyed slot (only the port's descriptor: the concrete type and the migrations stay as the
    // provider registered them) and registers the decorator as the port.
    private static void Decorate<TPort>(IServiceCollection services, Func<TPort, IAccessInvalidator, TPort> decorate)
        where TPort : class
    {
        var original = services.LastOrDefault(d => d.ServiceType == typeof(TPort) && !d.IsKeyedService);
        if (original is null)
        {
            return;
        }

        for (var index = services.Count - 1; index >= 0; index--)
        {
            if (services[index].ServiceType == typeof(TPort) && !services[index].IsKeyedService)
            {
                services.RemoveAt(index);
            }
        }

        services.Add(AsKeyed(typeof(TPort), original));
        services.Add(new ServiceDescriptor(
            typeof(TPort),
            provider => decorate(
                provider.GetRequiredKeyedService<TPort>(InnerStoreKey),
                provider.GetRequiredService<IAccessInvalidator>()),
            ServiceLifetime.Singleton));
    }

    private static ServiceDescriptor AsKeyed(Type port, ServiceDescriptor original)
    {
        if (original.ImplementationInstance is { } instance)
        {
            return ServiceDescriptor.KeyedSingleton(port, InnerStoreKey, instance);
        }

        if (original.ImplementationFactory is { } factory)
        {
            return new ServiceDescriptor(port, InnerStoreKey, (provider, _) => factory(provider), original.Lifetime);
        }

        return new ServiceDescriptor(port, InnerStoreKey, original.ImplementationType!, original.Lifetime);
    }
}
