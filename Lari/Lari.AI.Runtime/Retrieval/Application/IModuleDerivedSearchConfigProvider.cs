using Lari.AI.Core.Retrieval.Domain;

namespace Lari.AI.Runtime.Retrieval.Application;

/// <summary>
/// Derives the default <see cref="HybridSearchConfig"/> from the modules
/// enabled for a tenant. Lowest-priority tier in the
/// resolution chain: agent policy &gt; collection config &gt; this default.
/// </summary>
public interface IModuleDerivedSearchConfigProvider
{
    /// <summary>
    /// Returns the module-derived default for <paramref name="tenantId"/>.
    /// Vector/graph are on only when a module of that category is enabled;
    /// keyword search is always on so a default search never returns empty.
    /// </summary>
    ValueTask<HybridSearchConfig> GetDefaultAsync(
        string tenantId,
        CancellationToken cancellationToken = default);
}
