using Lari.AI.Core.Generation.Domain;

namespace Lari.AI.Core.Generation.Ports;

/// <summary>
/// Designs synthetic voices in two steps: <see cref="DesignAsync"/> returns previews and stores nothing;
/// <see cref="CreateVoiceAsync"/> creates the voice of one preview after a human chose it.
/// </summary>
public interface IVoiceDesignClient
{
    /// <summary>Designs voice previews from a description.</summary>
    Task<VoiceDesignResult> DesignAsync(VoiceDesignRequest request, CancellationToken cancellationToken = default);

    /// <summary>Creates a voice from a chosen preview.</summary>
    Task<VoiceCreationResult> CreateVoiceAsync(VoiceCreationRequest request, CancellationToken cancellationToken = default);
}

/// <summary>Provider-specific factory for <see cref="IVoiceDesignClient"/>.</summary>
public interface IVoiceDesignClientFactory
{
    /// <summary>Name of the provider module the factory serves.</summary>
    string ModuleName { get; }

    /// <summary>Creates a client from the module configuration (setting name to value).</summary>
    IVoiceDesignClient CreateClient(string moduleName, IReadOnlyDictionary<string, string> config);
}
