using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Core.Retrieval.Domain;

namespace Lari.AI.Runtime.Retrieval.Application;

/// <summary>
/// Maps the enabled modules of a tenant onto the strategy toggles of a
/// <see cref="HybridSearchConfig"/>. Mirrors the enablement
/// lookup of <see cref="RagModuleGuard"/> / <see cref="DefaultActiveVectorStoreProvider"/>,
/// but never throws: no vector/graph module enabled simply yields a
/// keyword-only default rather than a <see cref="ModuleNotEnabledException"/>.
/// </summary>
public sealed class ModuleDerivedSearchConfigProvider : IModuleDerivedSearchConfigProvider
{
    private readonly IModuleRegistry _moduleRegistry;
    private readonly IModuleEnablementStore _enablementStore;

    /// <summary>Creates the provider over the module registry and the enablement store.</summary>
    public ModuleDerivedSearchConfigProvider(
        IModuleRegistry moduleRegistry,
        IModuleEnablementStore enablementStore)
    {
        _moduleRegistry = moduleRegistry;
        _enablementStore = enablementStore;
    }

    /// <inheritdoc />
    public async ValueTask<HybridSearchConfig> GetDefaultAsync(
        string tenantId,
        CancellationToken cancellationToken = default)
    {
        var vectorEnabled = await IsAnyEnabledAsync(
            ModuleCategory.VectorStorage,
            tenantId,
            cancellationToken);
        var graphEnabled = await IsAnyEnabledAsync(
            ModuleCategory.GraphStorage,
            tenantId,
            cancellationToken);

        return new HybridSearchConfig
        {
            VectorEnabled = vectorEnabled,
            KeywordEnabled = true,
            GraphEnabled = graphEnabled
        };
    }

    private async ValueTask<bool> IsAnyEnabledAsync(
        ModuleCategory category,
        string tenantId,
        CancellationToken cancellationToken)
    {
        foreach (var module in _moduleRegistry.ListRegistered())
        {
            if (module.Category != category)
            {
                continue;
            }

            var record = await _enablementStore.GetAsync(
                tenantId,
                module.Name,
                cancellationToken);
            if (record.IsEnabled)
            {
                return true;
            }
        }

        return false;
    }
}
