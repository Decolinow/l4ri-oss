using Lari.AI.Core.Generation.Domain;

namespace Lari.AI.Core.Generation.Ports;

/// <summary>
/// Produces video bytes for one <see cref="VideoGenerationRequest"/>. The
/// implementation returns content; persistence is owned by the caller.
/// </summary>
public interface IVideoGenerationClient
{
    /// <summary>Generates a video for the request.</summary>
    Task<VideoGenerationResult> GenerateAsync(VideoGenerationRequest request, CancellationToken cancellationToken = default);
}

/// <summary>Provider-specific factory for <see cref="IVideoGenerationClient"/>.</summary>
public interface IVideoGenerationClientFactory
{
    /// <summary>Name of the provider module the factory serves.</summary>
    string ModuleName { get; }

    /// <summary>Creates a client from the module configuration (setting name to value).</summary>
    IVideoGenerationClient CreateClient(string moduleName, IReadOnlyDictionary<string, string> config);
}
