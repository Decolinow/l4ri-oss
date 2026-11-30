using Lari.AI.Core.Modules.Domain;

namespace Lari.AI.Core.Modules.Ports;

/// <summary>
/// Tenant-scoped enable/disable preference for a wired <see cref="ModuleDescriptor"/>.
/// Enforced at the domain layer, not just the admin surface — see
/// <c>ModuleGatedAgentRegistry</c>, <c>ModuleGatedToolRegistry</c>,
/// <c>ModuleGatedRagCatalogStore</c>/<c>RagModuleGuard</c>, and
/// <c>TenantAwareChatClientProvider</c>, all of which check this store before
/// letting a disabled module's capability run and throw
/// <see cref="ModuleNotEnabledException"/> when it isn't enabled — see
/// See the module enablement guide.
/// </summary>
public interface IModuleEnablementStore
{
    /// <summary>
    /// Returns the enablement of the module for the tenant; the default record (disabled) when none is stored.
    /// </summary>
    ValueTask<ModuleEnablementRecord> GetAsync(
        string tenantId,
        string moduleName,
        CancellationToken cancellationToken = default);

    /// <summary>Lists the stored enablement records of the tenant.</summary>
    ValueTask<IReadOnlyList<ModuleEnablementRecord>> ListAsync(
        string tenantId,
        CancellationToken cancellationToken = default);

    /// <summary>Creates or replaces a record.</summary>
    ValueTask UpsertAsync(
        ModuleEnablementRecord record,
        CancellationToken cancellationToken = default);
}
