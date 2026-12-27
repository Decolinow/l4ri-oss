namespace Lari.AI.Core.Voice.Ports;

/// <summary>A user's acceptance of the notice shown before the microphone is first used.</summary>
/// <param name="Version">The version of the notice text that was accepted.</param>
/// <param name="AcceptedAt">When it was accepted.</param>
public sealed record VoiceConsent(string Version, DateTimeOffset AcceptedAt);

/// <summary>What each user did with voice: the notice accepted and the seconds of voice used per day.</summary>
public interface IVoiceActivityStore
{
    /// <summary>The notice the user accepted last; <c>null</c> when none was accepted.</summary>
    Task<VoiceConsent?> GetConsentAsync(string tenantId, string userId, CancellationToken cancellationToken = default);

    /// <summary>Saves the acceptance of the user, replacing an earlier one.</summary>
    Task SaveConsentAsync(string tenantId, string userId, VoiceConsent consent, CancellationToken cancellationToken = default);

    /// <summary>The seconds of voice the user used on the day.</summary>
    Task<long> GetSecondsAsync(string tenantId, string userId, DateOnly day, CancellationToken cancellationToken = default);

    /// <summary>The seconds each user of the tenant used on the day; users who used none are left out.</summary>
    Task<IReadOnlyDictionary<string, long>> ListSecondsAsync(string tenantId, DateOnly day, CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyDictionary<string, long>>(new Dictionary<string, long>());

    /// <summary>
    /// Adds <paramref name="seconds"/> to the day only when the total stays within <paramref name="limitSeconds"/>, as one atomic
    /// step. Returns <c>false</c>, adding nothing, when it would pass the limit.
    /// </summary>
    Task<bool> TryAddSecondsAsync(string tenantId, string userId, DateOnly day, long seconds, long limitSeconds, CancellationToken cancellationToken = default);

    /// <summary>Gives back seconds added for work that failed.</summary>
    Task RemoveSecondsAsync(string tenantId, string userId, DateOnly day, long seconds, CancellationToken cancellationToken = default);
}
