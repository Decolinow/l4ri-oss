using Lari.AI.Core.Generation.Domain;

namespace Lari.AI.Core.Generation.Ports;

/// <summary>Turns speech into text (and timed segments, when the provider gives them) for one <see cref="TranscriptionRequest"/>.</summary>
public interface ITranscriptionClient
{
    /// <summary>Transcribes the audio.</summary>
    Task<TranscriptionResult> TranscribeAsync(TranscriptionRequest request, CancellationToken cancellationToken = default);
}

/// <summary>Provider-specific factory for <see cref="ITranscriptionClient"/>.</summary>
public interface ITranscriptionClientFactory
{
    /// <summary>Name of the provider module the factory serves.</summary>
    string ModuleName { get; }

    /// <summary>Creates a client from the module configuration (setting name to value).</summary>
    ITranscriptionClient CreateClient(string moduleName, IReadOnlyDictionary<string, string> config);
}
