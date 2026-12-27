using Lari.AI.Core.Voice.Domain;

namespace Lari.AI.Core.Voice.Ports;

/// <summary>Audio ready for a transcription engine.</summary>
/// <param name="Wav">A WAV file: 16 kHz, mono, 16-bit PCM.</param>
/// <param name="DurationSeconds">The length of <paramref name="Wav"/>.</param>
public sealed record PreparedVoiceAudio(byte[] Wav, double DurationSeconds);

/// <summary>Turns recorded audio into the one format transcription engines receive.</summary>
public interface IVoiceAudioConverter
{
    /// <summary>
    /// Converts the audio, decoding at most <paramref name="maxSeconds"/>. A result of that length means the audio is at least
    /// that long, so a caller asks for more than its limit and refuses what passes it.
    /// </summary>
    /// <exception cref="VoiceRefusedException">The format is not accepted, the audio cannot be decoded or the converter is missing.</exception>
    Task<PreparedVoiceAudio> ConvertAsync(byte[] audio, string contentType, int maxSeconds, CancellationToken cancellationToken = default);
}
