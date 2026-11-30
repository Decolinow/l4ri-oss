using System.Collections.Concurrent;
using Lari.AI.Storage.Infrastructure;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Storage.Domain;
using Lari.AI.Storage.Ports;
using Microsoft.Extensions.Configuration;

namespace Lari.AI.Storage.Application;

/// <summary>
/// Resolves a storage <b>usage</b> to the provider selected <b>by host
/// definition</b> (<c>Modules:storage:*</c>) and gated on the provider module
/// being <b>enabled for the tenant</b>.
/// </summary>
/// <remarks>
/// Resolution order:
/// <list type="number">
/// <item>tenant override in <see cref="IStoragePreferenceStore"/> — lets a
/// tenant pick a different provider for a usage than the host default without
/// a host config change;</item>
/// <item>host config <c>Modules:storage:Bindings:{usage}</c> → provider name;</item>
/// <item>host config <c>Modules:storage:DefaultProvider</c> (default <c>storage-local</c>);</item>
/// <item>lookup the name in <see cref="IStorageProviderRegistry"/> — unknown
/// name → <see cref="StorageProviderNotConfiguredException"/>;</item>
/// <item>gate: the provider module must be enabled for the tenant in
/// <see cref="IModuleEnablementStore"/> — disabled/missing →
/// <see cref="ModuleNotEnabledException"/> (mapped to HTTP 403 by the existing
/// handler). There is never a silent fallback, even from step 1: a tenant
/// override naming a disabled provider still gates here, exactly like a host
/// binding would.</item>
/// </list>
/// The returned storage is layered: the registry applied the provider's <c>BasePath</c>, and this resolver adds the
/// tenant segment when the verified layout (see <see cref="StorageLayoutVerifier"/>) has the tenant prefix on, so two
/// tenants never read each other's objects. Consumers keep logical keys.
/// A renamed usage keeps its deprecated names readable (see
/// <see cref="StorageUsages.GetLegacyAliases"/>): steps 1 and 2 probe the usage
/// first and then its aliases, layer by layer, so <c>social-media</c> still
/// resolves a stored <c>channel-media</c> preference or binding when no
/// <c>social-media</c> one exists. The alias changes which key is read, never
/// which provider is accepted; steps 4 and 5 are unchanged.
/// </remarks>
public sealed class StorageUsageResolver(
    IConfiguration configuration,
    IStorageProviderRegistry registry,
    IModuleRegistry moduleRegistry,
    IModuleEnablementStore enablementStore,
    IStoragePreferenceStore preferenceStore,
    StorageLayoutVerifier layoutVerifier) : IStorageUsageResolver
{
    /// <summary>Default provider used when no usage binding and no host default are configured.</summary>
    public const string DefaultProviderName = "storage-local";

    // descriptors are process-wide and fixed once the container is built,
    // so the registry scan happens once (lazily on first resolve) instead of on
    // every resolve.
    private readonly Lazy<IReadOnlyList<ModuleDescriptor>> _descriptors =
        new(() => moduleRegistry.ListRegistered());

    // the tenant layer is cached per (provider, tenant) so a resolve does not allocate a decorator each time.
    private readonly ConcurrentDictionary<(string Provider, string Tenant), IObjectStorage> _tenantScoped = new();

    /// <inheritdoc />
    public async Task<IObjectStorage> ResolveAsync(
        string usage,
        string tenantId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        ArgumentException.ThrowIfNullOrWhiteSpace(usage);
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);

        var names = new List<string>(1) { usage };
        names.AddRange(StorageUsages.GetLegacyAliases(usage));

        string? providerName = null;
        foreach (var name in names)
        {
            var preference = await preferenceStore.GetAsync(tenantId, name, cancellationToken).ConfigureAwait(false);
            providerName = preference?.ProviderName?.Trim();
            if (!string.IsNullOrWhiteSpace(providerName))
            {
                break;
            }
        }

        if (string.IsNullOrWhiteSpace(providerName))
        {
            foreach (var name in names)
            {
                providerName = ReadConfiguredProviderName(configuration, name);
                if (!string.IsNullOrWhiteSpace(providerName))
                {
                    break;
                }
            }
        }

        if (string.IsNullOrWhiteSpace(providerName))
        {
            providerName = configuration["Modules:storage:DefaultProvider"]?.Trim();
        }

        if (string.IsNullOrWhiteSpace(providerName))
        {
            providerName = DefaultProviderName;
        }

        var provider = registry.TryGet(providerName)
            ?? throw new StorageProviderNotConfiguredException(providerName);

        cancellationToken.ThrowIfCancellationRequested();

        var descriptor = _descriptors.Value
            .FirstOrDefault(m => m.Name.Equals(providerName, StringComparison.OrdinalIgnoreCase));
        if (descriptor is null || descriptor.Category != ModuleCategory.Storage)
        {
            throw new StorageProviderNotConfiguredException(providerName);
        }

        var enablement = await enablementStore.GetAsync(tenantId, descriptor.Name, cancellationToken).ConfigureAwait(false);
        if (!enablement.IsEnabled)
        {
            throw new ModuleNotEnabledException(descriptor.Name);
        }

        // layout: verified once per provider and process (a marker mismatch throws with the fix), then every
        // tenant gets its own folder when the layout says so.
        var layout = await layoutVerifier.EnsureAsync(descriptor.Name, cancellationToken).ConfigureAwait(false);
        return layout.TenantPrefix
            ? _tenantScoped.GetOrAdd(
                (descriptor.Name, tenantId),
                static (key, inner) => new PrefixedObjectStorage(inner, StorageTenantSegment.For(key.Tenant)),
                provider)
            : provider;
    }

    /// <summary>
    /// Reads the per-usage binding. The storage guide documents the key as
    /// <c>Bindings:{Usage}</c> (Pascal case, e.g. <c>Bindings:SocialMedia</c>)
    /// while the runtime usage id is lower-kebab (<c>social-media</c>) — both
    /// forms are honored. Values are trimmed so surrounding whitespace
    /// cannot break the registry lookup.
    /// </summary>
    internal static string? ReadConfiguredProviderName(IConfiguration configuration, string usage)
    {
        var pascalUsage = ToPascalCase(usage);
        var bindingKeys = new[]
        {
            $"Modules:storage:Bindings:{usage}",
            pascalUsage.Equals(usage, StringComparison.Ordinal) ? null : $"Modules:storage:Bindings:{pascalUsage}",
        };

        foreach (var bindingKey in bindingKeys)
        {
            if (bindingKey is null)
            {
                continue;
            }

            var value = configuration[bindingKey]?.Trim();
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value;
            }
        }

        return null;
    }

    /// <summary>
    /// The provider a usage resolves to by the host definition alone (the binding of the usage or of its deprecated aliases, else
    /// <c>Modules:storage:DefaultProvider</c>, else <see cref="DefaultProviderName"/>): the tenant preference and the module gate are left out.
    /// </summary>
    internal static string HostProviderNameFor(IConfiguration configuration, string usage)
    {
        foreach (var name in new[] { usage }.Concat(StorageUsages.GetLegacyAliases(usage)))
        {
            var bound = ReadConfiguredProviderName(configuration, name);
            if (!string.IsNullOrWhiteSpace(bound))
            {
                return bound;
            }
        }

        var fallback = configuration["Modules:storage:DefaultProvider"]?.Trim();
        return string.IsNullOrWhiteSpace(fallback) ? DefaultProviderName : fallback;
    }

    private static string ToPascalCase(string usage)
        => string.Join(string.Empty, usage
            .Split('-', StringSplitOptions.RemoveEmptyEntries)
            .Select(part => part.Length == 0 ? part : char.ToUpperInvariant(part[0]) + part[1..]));
}
