namespace Lari.AI.Providers.VoiceStudio.VoiceCloning;

/// <summary>What the VoiceStudio service reports about itself.</summary>
/// <param name="ActiveEngine">The id of the active speech engine (<c>active</c> of <c>GET /engines/tts</c>), or null when absent.</param>
/// <param name="ActiveModel">The model of the active engine (<c>active_model</c> of <c>GET /engines/tts</c>), or null when absent.</param>
/// <param name="Version">The service version (<c>version</c> of <c>GET /health</c>), or null when absent.</param>
/// <param name="ModelLoaded">
/// Whether the active model finished loading (<c>loaded</c> of <c>GET /model/status</c>), or null when the service does not answer that
/// route. The service reports its active engine while the weights are still loading.
/// </param>
public sealed record VoiceStudioServiceStatus(string? ActiveEngine, string? ActiveModel, string? Version, bool? ModelLoaded = null);

/// <summary>
/// VoiceStudio operations outside the generic voice-cloning contract. The voice-cloning client the VoiceStudio factory creates
/// implements this interface, so a host that holds that client can cast to it; the same host policy, module configuration and key
/// apply to every call.
/// </summary>
public interface IVoiceStudioServiceOperations
{
    /// <summary>
    /// Reads <c>GET /health</c>, <c>GET /engines/tts</c> and <c>GET /model/status</c>. Throws <see cref="Exceptions.VoiceStudioException"/>
    /// when either of the first two fails; a failed model status only leaves <see cref="VoiceStudioServiceStatus.ModelLoaded"/> null.
    /// </summary>
    Task<VoiceStudioServiceStatus> GetServiceStatusAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes a voice profile with <c>DELETE /profiles/{id}</c>. True when the service answered success; false when it answered
    /// 404 (the profile is not there, so nothing was deleted). Any other failure throws <see cref="Exceptions.VoiceStudioException"/>.
    /// </summary>
    Task<bool> DeleteProfileAsync(string voiceProfileId, CancellationToken cancellationToken = default);
}
