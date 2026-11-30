using Lari.AI.Core.Placeholders.Domain;

namespace Lari.AI.Core.Placeholders.Ports;

/// <summary>Stores the tenant-defined placeholders.</summary>
public interface IPlaceholderRegistry
{
    /// <summary>Lists the placeholders of the tenant.</summary>
    ValueTask<IReadOnlyList<PlaceholderDefinition>> ListAsync(
        string tenantId,
        CancellationToken cancellationToken = default);

    /// <summary>Returns the placeholder with that name, or <c>null</c>.</summary>
    ValueTask<PlaceholderDefinition?> GetAsync(
        string name,
        string tenantId,
        CancellationToken cancellationToken = default);

    /// <summary>Creates or replaces a placeholder.</summary>
    ValueTask UpsertAsync(
        PlaceholderDefinition definition,
        CancellationToken cancellationToken = default);

    /// <summary>Removes the placeholder; <c>false</c> when there was none.</summary>
    ValueTask<bool> RemoveAsync(
        string name,
        string tenantId,
        CancellationToken cancellationToken = default);
}
