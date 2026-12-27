using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Modules.Ports;

namespace Lari.AI.Runtime.Retrieval.Application;

/// <summary>
/// Shared resolution chain behind <see cref="DefaultActiveVectorStoreProvider"/>
/// and <see cref="DefaultActiveGraphStoreProvider"/>. Both
/// providers are thin wrappers over this one, category-parameterized helper —
/// no duplicate persistence code path for VectorStorage/GraphStorage, and any
/// future category that grows a second interchangeable implementation gets the
/// same binding mechanism for free.
///
/// Precedence, highest to lowest:
/// <list type="number">
/// <item><b>Capability binding store</b> — <see cref="ICapabilityBackendBindingStore"/>,
/// written through the admin backend-bindings surface.</item>
/// <item><b>Legacy module-config keys</b> — <c>_system/{configKeyBase}:{capability}</c>
/// then the capability-agnostic <c>_system/{configKeyBase}</c>, written by the
/// older active-store admin surface. Kept so existing hosts that only ever
/// set the legacy key keep resolving.</item>
/// <item><b>First enabled module</b> of the category for the tenant, a persistent one before a process-local one
/// (<see cref="ModuleDescriptor.IsProcessLocal"/>).</item>
/// </list>
/// Every candidate name is re-validated against <see cref="IModuleRegistry"/>
/// (registered + matching category) and <see cref="IModuleEnablementStore"/> on
/// read, mirroring the admin surface's "never silently accept an unregistered
/// name" rule.
/// </summary>
internal static class CapabilityBackendBindingResolver
{
    public static async ValueTask<string?> ResolveAsync(
        IModuleRegistry moduleRegistry,
        IModuleEnablementStore enablementStore,
        ICapabilityBackendBindingStore? bindingStore,
        IModuleConfigStore? configStore,
        ModuleCategory category,
        string configKeyBase,
        string tenantId,
        string capability,
        CancellationToken cancellationToken = default)
    {
        if (bindingStore is not null)
        {
            var bound = await bindingStore.GetAsync(
                tenantId, category, capability, cancellationToken);
            if (await IsRegisteredAndEnabledAsync(
                bound, moduleRegistry, enablementStore, category, tenantId, cancellationToken))
            {
                return bound;
            }
        }

        if (configStore is not null)
        {
            // Capability-scoped tenant preference first, then the legacy
            // capability-agnostic key — so a tenant can bind capabilities to
            // different clusters without breaking existing hosts that only
            // ever set the legacy key.
            var config = await configStore.GetAsync(
                tenantId, "_system", $"{configKeyBase}:{capability}", cancellationToken)
                ?? await configStore.GetAsync(
                    tenantId, "_system", configKeyBase, cancellationToken);
            var legacyValue = config?.Value;
            if (await IsRegisteredAndEnabledAsync(
                legacyValue, moduleRegistry, enablementStore, category, tenantId, cancellationToken))
            {
                return legacyValue;
            }
        }

        // Stable sort: registration order decides among modules of the same kind.
        var categoryModules = moduleRegistry.ListRegistered()
            .Where(module => module.Category == category)
            .OrderBy(module => module.IsProcessLocal)
            .ToArray();

        foreach (var module in categoryModules)
        {
            var record = await enablementStore.GetAsync(
                tenantId, module.Name, cancellationToken);
            if (record.IsEnabled)
            {
                return module.Name;
            }
        }

        return null;
    }

    private static async ValueTask<bool> IsRegisteredAndEnabledAsync(
        string? moduleName,
        IModuleRegistry moduleRegistry,
        IModuleEnablementStore enablementStore,
        ModuleCategory category,
        string tenantId,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(moduleName))
        {
            return false;
        }

        var registered = moduleRegistry.ListRegistered()
            .Any(module => module.Name.Equals(moduleName, StringComparison.OrdinalIgnoreCase)
                        && module.Category == category);
        if (!registered)
        {
            return false;
        }

        var record = await enablementStore.GetAsync(tenantId, moduleName, cancellationToken);
        return record.IsEnabled;
    }
}
