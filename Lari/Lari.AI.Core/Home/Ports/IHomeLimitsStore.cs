using Lari.AI.Core.Home.Domain;

namespace Lari.AI.Core.Home.Ports;

/// <summary>Stores the limits a tenant saved.</summary>
public interface IHomeLimitsStore
{
    /// <summary>The saved limits, or <c>null</c> when the tenant uses <see cref="HomeOptions.DefaultLimits"/>.</summary>
    ValueTask<HomeLimits?> GetAsync(string tenantId, CancellationToken cancellationToken = default);
    /// <summary>Saves the limits of a tenant.</summary>
    ValueTask UpsertAsync(string tenantId, HomeLimits limits, CancellationToken cancellationToken = default);
}
