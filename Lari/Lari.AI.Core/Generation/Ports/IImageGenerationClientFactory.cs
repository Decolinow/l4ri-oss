using Lari.AI.Core.Generation.Domain;

namespace Lari.AI.Core.Generation.Ports;

/// <summary>
/// Produces image bytes for one <see cref="ImageGenerationRequest"/>. The
/// implementations return content, never a storage key; persistence is owned
/// by the caller.
/// </summary>
public interface IImageGenerationClient
{
    /// <summary>Generates images for the request.</summary>
    Task<ImageGenerationResult> GenerateAsync(ImageGenerationRequest request, CancellationToken cancellationToken = default);
}

/// <summary>
/// Provider-specific factory for <see cref="IImageGenerationClient"/>,
/// mirroring <see cref="Lari.AI.Core.Providers.Ports.IChatClientFactory"/>'s
/// shape so a provider package author already familiar with wiring a chat
/// client recognizes the pattern immediately.
/// </summary>
public interface IImageGenerationClientFactory
{
    /// <summary>Name of the provider module the factory serves.</summary>
    string ModuleName { get; }

    /// <summary>Creates a client from the module configuration (setting name to value).</summary>
    IImageGenerationClient CreateClient(string moduleName, IReadOnlyDictionary<string, string> config);
}
