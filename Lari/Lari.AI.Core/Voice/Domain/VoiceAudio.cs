namespace Lari.AI.Core.Voice.Domain;

/// <summary>The audio formats the voice ports agree on.</summary>
public static class VoiceAudio
{
    /// <summary>Samples per second of the audio a streaming transcription session receives.</summary>
    public const int StreamingSampleRate = 16000;

    /// <summary>Channels of the audio a streaming transcription session receives (mono).</summary>
    public const int StreamingChannels = 1;

    /// <summary>Bits per sample of the audio a streaming transcription session receives (signed, little-endian PCM).</summary>
    public const int StreamingBitsPerSample = 16;
}

/// <summary>Keys of <c>SpeechSynthesisRequest.Settings</c> that every speech provider reads the same way.</summary>
public static class VoiceSynthesisSettings
{
    /// <summary>Speaking rate as an invariant-culture number, <c>1</c> being normal. A provider that cannot change it ignores it.</summary>
    public const string Speed = "speed";
}
