using Lari.AI.Core.Voice.Domain;

namespace Lari.AI.Core.Voice.Ports;

/// <summary>
/// The one way audio from any channel becomes the text of a message: it applies the tenant's limits, converts the audio,
/// transcribes it with the tenant's engine, and records cost and audit.
/// </summary>
public interface IVoiceInputService
{
    /// <summary>Transcribes the audio. Audio over a limit is refused whole, never cut.</summary>
    /// <exception cref="VoiceRefusedException">The audio is refused or the engine is unavailable.</exception>
    Task<VoiceTranscript> TranscribeAsync(VoiceInputRequest request, CancellationToken cancellationToken = default);
}
