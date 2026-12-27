using Lari.AI.Core.Home.Domain;

namespace Lari.AI.Core.Home.Ports;

/// <summary>
/// Talks to the home of a tenant. It does not check grants, risk or limits: the caller does that first. A home that does not
/// answer is reported in the result and nothing is queued for later.
/// </summary>
public interface IHomeAutomationClient
{
    /// <summary>Tries the saved connection and reports what it found.</summary>
    ValueTask<HomeConnectionProbe> ProbeAsync(string tenantId, CancellationToken cancellationToken = default);
    /// <summary>The health of the connection, without going to the network.</summary>
    ValueTask<HomeHealth> GetHealthAsync(string tenantId, CancellationToken cancellationToken = default);
    /// <summary>The enabled entities of the home; empty when none is known.</summary>
    ValueTask<IReadOnlyList<HomeEntity>> ListEntitiesAsync(string tenantId, CancellationToken cancellationToken = default);
    /// <summary>One entity, or <c>null</c> when the home has no such entity.</summary>
    ValueTask<HomeEntity?> GetEntityAsync(string tenantId, string entityId, CancellationToken cancellationToken = default);
    /// <summary>Runs an action.</summary>
    ValueTask<HomeCallResult> CallAsync(string tenantId, HomeServiceCall call, CancellationToken cancellationToken = default);
    /// <summary>The changes of the home until the token is cancelled.</summary>
    IAsyncEnumerable<HomeStateChange> WatchAsync(string tenantId, CancellationToken cancellationToken = default);
}
