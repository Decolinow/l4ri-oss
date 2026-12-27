using Lari.AI.Core.Home.Domain;

namespace Lari.AI.Core.Home.Ports;

/// <summary>Stores the connection of each tenant with its home.</summary>
public interface IHomeConnectionStore
{
    /// <summary>The connection, or <c>null</c> when the tenant has none.</summary>
    ValueTask<HomeConnection?> GetAsync(string tenantId, CancellationToken cancellationToken = default);
    /// <summary>The connections of every tenant, for health checks.</summary>
    ValueTask<IReadOnlyList<HomeConnection>> ListAllAsync(CancellationToken cancellationToken = default);
    /// <summary>Creates or replaces the connection of a tenant.</summary>
    ValueTask UpsertAsync(HomeConnection connection, CancellationToken cancellationToken = default);
    /// <summary>Saves the result of a health check; does nothing when the tenant has no connection.</summary>
    ValueTask SetHealthAsync(string tenantId, HomeHealth health, CancellationToken cancellationToken = default);
    /// <summary>Deletes the connection; <c>false</c> when there was none.</summary>
    ValueTask<bool> DeleteAsync(string tenantId, CancellationToken cancellationToken = default);
}
