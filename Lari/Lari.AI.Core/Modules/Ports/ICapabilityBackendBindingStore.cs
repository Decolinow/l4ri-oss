using Lari.AI.Core.Modules.Domain;

namespace Lari.AI.Core.Modules.Ports;

/// <summary>
/// Tenant-scoped, capability-scoped binding from a backend category (e.g.
/// <see cref="ModuleCategory.VectorStorage"/>/<see cref="ModuleCategory.GraphStorage"/>)
/// to the registered <see cref="ModuleDescriptor.Name"/> that answers for it.
/// Generalizes "which module answers for this tenant+capability" across
/// any module category that supports more than one interchangeable backend, so
/// RAG and Memory can point at different — independently scaled — clusters.
///
/// Resolution precedence lives in the active-store providers, not here: this
/// store only persists and returns the *choice*, never validates the module
/// name against <see cref="IModuleRegistry"/> (the admin surface does that on
/// write; the providers re-check category + enablement on read).
/// </summary>
public interface ICapabilityBackendBindingStore
{
    /// <summary>
    /// Returns the module name bound to the given (tenant, category,
    /// capability), or <c>null</c> when the tenant has no binding for it.
    /// </summary>
    ValueTask<string?> GetAsync(
        string tenantId,
        ModuleCategory category,
        string capability,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Records (or overwrites) the module name bound to the given
    /// (tenant, category, capability). Implementations stamp
    /// <see cref="CapabilityBackendBinding.UpdatedAt"/>.
    /// </summary>
    ValueTask UpsertAsync(
        string tenantId,
        ModuleCategory category,
        string capability,
        string moduleName,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns every binding the tenant holds across all categories and
    /// capabilities — read-back for the admin surface and the control
    /// plane's <c>resolve-backend-binding</c> replication.
    /// </summary>
    ValueTask<IReadOnlyList<CapabilityBackendBinding>> ListAsync(
        string tenantId,
        CancellationToken cancellationToken = default);
}
