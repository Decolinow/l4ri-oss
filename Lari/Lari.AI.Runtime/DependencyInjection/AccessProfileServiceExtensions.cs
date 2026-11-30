using Lari.AI.Core.Identity.Ports;
using Lari.AI.Runtime.Identity.Application;
using Lari.AI.Runtime.Identity.Authorization;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Composes the access profile model: the effective access resolver, the permission catalogue and the administration service.</summary>
public static class AccessProfileServiceExtensions
{
    /// <summary>
    /// Registers (without replacing what the host already registered) the store-backed <see cref="IEffectiveAccessResolver"/>, the
    /// <see cref="IPermissionCatalog"/>, the no-op <see cref="IAccessInvalidator"/> and the <see cref="AccessProfileService"/>.
    /// <para>
    /// Extension point for a cache: a host (or a later package) registers a caching <see cref="IEffectiveAccessResolver"/> and an
    /// <see cref="IAccessInvalidator"/> before calling this method, or replaces them after; no caller of the resolver changes.
    /// </para>
    /// </summary>
    public static IServiceCollection AddLariAccessProfiles(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddSingleton<IAccessInvalidator>(NoOpAccessInvalidator.Instance);
        services.TryAddSingleton<IEffectiveAccessResolver, StoreEffectiveAccessResolver>();
        services.TryAddSingleton<IPermissionCatalog, PermissionCatalogService>();
        services.TryAddSingleton<AccessProfileService>();
        return services;
    }
}
