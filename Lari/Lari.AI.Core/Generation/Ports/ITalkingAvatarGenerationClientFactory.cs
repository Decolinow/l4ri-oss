using Lari.AI.Core.Generation.Domain;

namespace Lari.AI.Core.Generation.Ports;

/// <summary>
/// Produces a lip-synced video for one <see cref="TalkingAvatarGenerationRequest"/>. A provider that supports
/// restart also implements <c>IAsyncGenerationClient&lt;TalkingAvatarGenerationRequest, TalkingAvatarGenerationResult&gt;</c>.
/// </summary>
public interface ITalkingAvatarGenerationClient
{
    /// <summary>Generates a talking-avatar video for the request.</summary>
    Task<TalkingAvatarGenerationResult> GenerateAsync(
        TalkingAvatarGenerationRequest request,
        CancellationToken cancellationToken = default);
}

/// <summary>Provider-specific factory for <see cref="ITalkingAvatarGenerationClient"/>.</summary>
public interface ITalkingAvatarGenerationClientFactory
{
    /// <summary>Name of the provider module the factory serves.</summary>
    string ModuleName { get; }

    /// <summary>Creates a client from the module configuration (setting name to value).</summary>
    ITalkingAvatarGenerationClient CreateClient(string moduleName, IReadOnlyDictionary<string, string> config);
}
