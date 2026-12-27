using Lari.AI.Core.Voice.Domain;

namespace Lari.AI.Core.Voice.Ports;

/// <summary>
/// The saved voice settings: preferences per user, limits and engines per tenant. A read returns <c>null</c> when nothing was
/// saved, and the caller then uses the defaults of the type. A caller validates a value before saving it.
/// </summary>
public interface IVoiceSettingsStore
{
    /// <summary>The preferences the user saved.</summary>
    Task<VoicePreferences?> GetPreferencesAsync(string tenantId, string userId, CancellationToken cancellationToken = default);

    /// <summary>Saves the preferences of the user.</summary>
    Task SavePreferencesAsync(string tenantId, string userId, VoicePreferences preferences, CancellationToken cancellationToken = default);

    /// <summary>The limits the tenant saved.</summary>
    Task<VoiceLimitsOptions?> GetLimitsAsync(string tenantId, CancellationToken cancellationToken = default);

    /// <summary>Saves the limits of the tenant.</summary>
    Task SaveLimitsAsync(string tenantId, VoiceLimitsOptions limits, CancellationToken cancellationToken = default);

    /// <summary>The engines the tenant saved.</summary>
    Task<VoiceEngineOptions?> GetEnginesAsync(string tenantId, CancellationToken cancellationToken = default);

    /// <summary>Saves the engines of the tenant.</summary>
    Task SaveEnginesAsync(string tenantId, VoiceEngineOptions engines, CancellationToken cancellationToken = default);
}
