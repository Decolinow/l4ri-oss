using Lari.AI.Core.Voice.Domain;

namespace Lari.AI.Core.Voice.Ports;

/// <summary>
/// Turns speech into text while it is being said. Implemented only by providers that can; for the others, the audio of an
/// utterance is collected and transcribed with <c>ITranscriptionClient</c> when it ends.
/// </summary>
public interface IStreamingTranscriptionClient
{
    /// <summary>Opens a session. The caller disposes it, which also abandons any pending result.</summary>
    Task<IStreamingTranscriptionSession> OpenAsync(StreamingTranscriptionRequest request, CancellationToken cancellationToken = default);
}

/// <summary>
/// One open transcription session. Audio may be sent while <see cref="ReadUpdatesAsync"/> is being read; there is one sender and
/// one reader.
/// </summary>
public interface IStreamingTranscriptionSession : IAsyncDisposable
{
    /// <summary>Sends the next piece of audio, as PCM in the format given by <see cref="VoiceAudio"/>.</summary>
    ValueTask SendAsync(ReadOnlyMemory<byte> pcm, CancellationToken cancellationToken = default);

    /// <summary>Ends the current utterance, asking for its final result. The session stays open for the next one.</summary>
    ValueTask EndUtteranceAsync(CancellationToken cancellationToken = default);

    /// <summary>Says no more audio will come. <see cref="ReadUpdatesAsync"/> ends after the last result.</summary>
    ValueTask CompleteAsync(CancellationToken cancellationToken = default);

    /// <summary>The results, in order, as they are produced.</summary>
    IAsyncEnumerable<TranscriptionUpdate> ReadUpdatesAsync(CancellationToken cancellationToken = default);
}

/// <summary>Provider-specific factory for <see cref="IStreamingTranscriptionClient"/>.</summary>
public interface IStreamingTranscriptionClientFactory
{
    /// <summary>Name of the provider module the factory serves.</summary>
    string ModuleName { get; }

    /// <summary>Creates a client from the module configuration (setting name to value).</summary>
    IStreamingTranscriptionClient CreateClient(string moduleName, IReadOnlyDictionary<string, string> config);
}
