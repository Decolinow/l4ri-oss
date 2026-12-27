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

    /// <summary>
    /// Counts one failure for the key and returns the new state. A key that is locked keeps its counter and reports
    /// <see cref="LoginAttemptIncrement.AlreadyLocked"/>; reaching <paramref name="maxAttempts"/> locks it for
    /// <paramref name="lockoutDuration"/>. The stores of LARI do this in one atomic operation, so failures counted at the same
    /// time by several replicas are all kept. This default reads and then writes, which is only safe for a single caller at a
    /// time: a store shared by replicas must override it.
    /// </summary>
    async ValueTask<LoginAttemptIncrement> IncrementAsync(
        string key,
        int maxAttempts,
        TimeSpan lockoutDuration,
        CancellationToken cancellationToken = default)
    {
        var current = await GetAsync(key, cancellationToken);
        var now = DateTimeOffset.UtcNow;
        if (current?.LockedUntil is { } lockedUntil && lockedUntil > now)
        {
            return new LoginAttemptIncrement(current, AlreadyLocked: true);
        }

        var count = (current?.FailureCount ?? 0) + 1;
        var state = new LoginAttemptState(count, count >= maxAttempts ? now.Add(lockoutDuration) : null);
        await SetAsync(key, state, cancellationToken);
        return new LoginAttemptIncrement(state, AlreadyLocked: false);
    }

    /// <summary>Removes the state of the key, for example after a successful login.</summary>
    ValueTask ResetAsync(
        string key,
        CancellationToken cancellationToken = default);
}

/// <summary>The result of <see cref="ILoginAttemptStore.IncrementAsync"/>.</summary>
/// <param name="State">The state of the key after the call.</param>
/// <param name="AlreadyLocked">The key was locked before the call, so nothing was counted.</param>
public sealed record LoginAttemptIncrement(LoginAttemptState State, bool AlreadyLocked);
