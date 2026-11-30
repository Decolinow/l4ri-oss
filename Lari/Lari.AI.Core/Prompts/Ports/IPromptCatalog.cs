using Lari.AI.Core.Prompts.Domain;

namespace Lari.AI.Core.Prompts.Ports;

/// <summary>
/// Tenant-aware catalog for reusable prompt templates. Empty TenantId means a
/// shared default; a tenant definition with the same key overrides it.
/// </summary>
public interface IPromptCatalog
{
    /// <summary>Lists the prompts of the tenant, optionally only those of one module.</summary>
    ValueTask<IReadOnlyList<PromptDefinition>> ListAsync(
        string tenantId,
        string? ownerModule = null,
        CancellationToken cancellationToken = default);

    /// <summary>Returns the prompt, or <c>null</c> when the tenant has none with that key.</summary>
    ValueTask<PromptDefinition?> GetAsync(
        string key,
        string tenantId,
        CancellationToken cancellationToken = default);

    /// <summary>Creates or replaces a prompt.</summary>
    ValueTask UpsertAsync(
        PromptDefinition prompt,
        CancellationToken cancellationToken = default);

    /// <summary>Removes the prompt; <c>false</c> when there was none.</summary>
    ValueTask<bool> RemoveAsync(
        string key,
        string tenantId,
        CancellationToken cancellationToken = default);
}
