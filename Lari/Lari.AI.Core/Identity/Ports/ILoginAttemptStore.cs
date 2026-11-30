using Lari.AI.Core.Identity.Domain;

namespace Lari.AI.Core.Identity.Ports;

/// <summary>Stores the failed-login counters used to lock accounts temporarily.</summary>
public interface ILoginAttemptStore
{
    /// <summary>Returns the state for the key, or <c>null</c> when there is none.</summary>
    ValueTask<LoginAttemptState?> GetAsync(
        string key,
        CancellationToken cancellationToken = default);

    /// <summary>Stores the state for the key.</summary>
    ValueTask SetAsync(
        string key,
        LoginAttemptState state,
        CancellationToken cancellationToken = default);

    /// <summary>Removes the state of the key, for example after a successful login.</summary>
    ValueTask ResetAsync(
        string key,
        CancellationToken cancellationToken = default);
}
