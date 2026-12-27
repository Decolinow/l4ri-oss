using Lari.AI.Core.Generation.Domain;
using Lari.AI.Core.Voice.Domain;

namespace Lari.AI.Core.Voice.Ports;

/// <summary>
/// Synthesizes speech and returns the audio while it is being produced. Optional: for a provider without it, each sentence is
/// synthesized whole with <c>ISpeechSynthesisClient</c>.
/// </summary>
public interface ISpeechSynthesisStreamClient
{
    /// <summary>Synthesizes the request, piece by piece. Cancelling or leaving the enumeration stops the synthesis.</summary>
    IAsyncEnumerable<SpeechAudioChunk> SynthesizeStreamAsync(SpeechSynthesisRequest request, CancellationToken cancellationToken = default);
}

/// <summary>Provider-specific factory for <see cref="ISpeechSynthesisStreamClient"/>.</summary>
public interface ISpeechSynthesisStreamClientFactory
{
    /// <summary>Name of the provider module the factory serves.</summary>
    string ModuleName { get; }

    /// <summary>Creates a client from the module configuration (setting name to value).</summary>
    ISpeechSynthesisStreamClient CreateClient(string moduleName, IReadOnlyDictionary<string, string> config);
}
