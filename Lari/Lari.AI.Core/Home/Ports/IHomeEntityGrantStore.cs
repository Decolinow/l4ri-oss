using Lari.AI.Core.Home.Domain;

namespace Lari.AI.Core.Home.Ports;

/// <summary>Stores which entities each user and profile may use, and what administrators set per entity.</summary>
public interface IHomeEntityGrantStore
{
    /// <summary>The entity ids granted to the subject; empty when nothing was granted.</summary>
    ValueTask<IReadOnlySet<string>> GetGrantsAsync(string tenantId, HomeGrantSubject subject, CancellationToken cancellationToken = default);
    /// <summary>Replaces the list of the subject.</summary>
    ValueTask SetGrantsAsync(string tenantId, HomeGrantSubject subject, IReadOnlyCollection<string> entityIds, CancellationToken cancellationToken = default);
    /// <summary>The settings of the entities that have any.</summary>
    ValueTask<IReadOnlyList<HomeEntitySettings>> ListSettingsAsync(string tenantId, CancellationToken cancellationToken = default);
    /// <summary>Creates or replaces the settings of one entity.</summary>
    ValueTask UpsertSettingsAsync(string tenantId, HomeEntitySettings settings, CancellationToken cancellationToken = default);
}
