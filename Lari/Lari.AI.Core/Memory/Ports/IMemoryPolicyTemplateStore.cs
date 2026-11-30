using Lari.AI.Core.Memory.Domain;

namespace Lari.AI.Core.Memory.Ports;

/// <summary>
/// Tenant-scoped store for <see cref="MemoryPolicy"/> templates. Distinct from
/// <c>IMemoryPolicyStore</c> (governance/retention) and
/// <c>IMemoryRankingPolicyStore</c> (scoped ranking policies); this one manages
/// named, agent-bindable templates.
/// </summary>
public interface IMemoryPolicyTemplateStore
{
    /// <summary>Returns the template, or <c>null</c> when the tenant has none with that id.</summary>
    ValueTask<MemoryPolicy?> GetAsync(
        Guid id,
        string tenantId,
        CancellationToken cancellationToken = default);

    /// <summary>Lists the templates of the tenant.</summary>
    ValueTask<IReadOnlyList<MemoryPolicy>> ListAsync(
        string tenantId,
        CancellationToken cancellationToken = default);

    /// <summary>Creates or replaces a template.</summary>
    ValueTask UpsertAsync(
        MemoryPolicy policy,
        CancellationToken cancellationToken = default);

    /// <summary>Deletes the template; <c>false</c> when there was none.</summary>
    ValueTask<bool> DeleteAsync(
        Guid id,
        string tenantId,
        CancellationToken cancellationToken = default);
}
