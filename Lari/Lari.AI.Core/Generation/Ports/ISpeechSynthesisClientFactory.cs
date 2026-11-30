using Lari.AI.Core.Generation.Domain;

namespace Lari.AI.Core.Generation.Ports;

/// <summary>
/// Produces synthesized speech audio for one <see cref="SpeechSynthesisRequest"/>.
/// The result carries the audio in <see cref="SpeechSynthesisResult.Content"/> when
/// the provider returns bytes; <see cref="SpeechSynthesisResult.StorageKey"/> is only
/// a provider-facing reference and never a data URI.
/// </summary>
public interface ISpeechSynthesisClient
{
    /// <summary>Synthesizes speech for the request.</summary>
    Task<SpeechSynthesisResult> SynthesizeAsync(SpeechSynthesisRequest request, CancellationToken cancellationToken = default);
}

/// <summary>Provider-specific factory for <see cref="ISpeechSynthesisClient"/>.</summary>
public interface ISpeechSynthesisClientFactory
{
    /// <summary>Name of the provider module the factory serves.</summary>
    string ModuleName { get; }

    /// <summary>Creates a client from the module configuration (setting name to value).</summary>
    ISpeechSynthesisClient CreateClient(string moduleName, IReadOnlyDictionary<string, string> config);
}
