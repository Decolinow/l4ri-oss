using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Modules.Ports;

namespace Lari.AI.Runtime.Retrieval.Application;

/// <summary>Checks that a tenant may use retrieval.</summary>
public static class RagModuleGuard
{
    /// <summary>
    /// Returns when no vector storage module is registered or one is enabled for the tenant; otherwise throws <see cref="Lari.AI.Core.Modules.Domain.ModuleNotEnabledException"/>.
    /// </summary>
    public static async ValueTask EnsureVectorStorageEnabled(
        IModuleRegistry moduleRegistry,
        IModuleEnablementStore enablementStore,
        string tenantId,
        CancellationToken cancellationToken = default)
    {
        var vectorModules = moduleRegistry.ListRegistered()
            .Where(m => m.Category == ModuleCategory.VectorStorage)
            .ToArray();

        if (vectorModules.Length == 0)
        {
            return;
        }

        foreach (var module in vectorModules)
        {
            var record = await enablementStore.GetAsync(
                tenantId, module.Name, cancellationToken);

            if (record.IsEnabled)
            {
                return;
            }
        }

        // R5.4: name every candidate module in the
        // message, not just the exception's ModuleName property — a caller
        // reading only ex.Message (e.g. surfaced to an admin) needs to know
        // which module(s) to enable, not just that "something" is disabled.
        throw new ModuleNotEnabledException(
            vectorModules[0].Name,
            $"No VectorStorage module is enabled for this tenant. Enable one of: "
                + $"{string.Join(", ", vectorModules.Select(m => m.Name))}.");
    }
}
