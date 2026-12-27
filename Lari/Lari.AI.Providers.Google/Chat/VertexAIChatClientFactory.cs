using Lari.AI.Core.Providers.Ports;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Providers.Google.Configuration;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;

namespace Lari.AI.Providers.Google.Chat;

/// <summary>Creates <see cref="VertexAIChatClient"/> instances for the <c>google</c> module from per-tenant configuration.</summary>
/// <param name="hostPolicy">Operator list of allowed API endpoints; the default (<c>googleapis.com</c>) is used when <see langword="null"/>.</param>
public sealed class VertexAIChatClientFactory(IOptions<GoogleVertexHostPolicy>? hostPolicy = null) : IChatClientFactory
{
    /// <summary>Module name served by this factory: <c>google</c>.</summary>
    public string ModuleName => "google";

    /// <inheritdoc/>
    /// <remarks>
    /// Reads <c>ProjectId</c> (required; a missing or blank value throws a <see cref="LariException"/> of category <see cref="LariErrorCategory.InvalidRequest"/> that names the parameter), <c>Location</c> (default <c>us-central1</c>), <c>ModelId</c>, <c>EmbedModel</c>, <c>ApiEndpoint</c>,
    /// <c>ModelPublisher</c>, <c>ModelPath</c>, <c>CachedContent</c>, <c>SafetySettings</c> and <c>DefaultThinkingLevel</c>. The endpoint is checked against the host policy before the client is built, so the application default credentials never go to an unlisted host.
    /// </remarks>
    public IChatClient CreateClient(string moduleName, IReadOnlyDictionary<string, string> config)
    {
        var options = new VertexAIOptions
        {
            ProjectId = config.TryGetValue("ProjectId", out var projectId) && !string.IsNullOrWhiteSpace(projectId)
                ? projectId
                : throw new LariException(LariErrorCategory.InvalidRequest, "Vertex AI requires the 'ProjectId' configuration value."),
            Location = config.TryGetValue("Location", out var location) ? location : "us-central1",
            ModelId = config.TryGetValue("ModelId", out var modelId) ? modelId : VertexAIOptions.DefaultModelId,
            EmbedModel = config.TryGetValue("EmbedModel", out var embedModel) ? embedModel : VertexAIOptions.DefaultEmbedModel,
            ApiEndpoint = config.TryGetValue("ApiEndpoint", out var apiEndpoint) ? apiEndpoint : null,
            ModelPublisher = config.TryGetValue("ModelPublisher", out var publisher) ? publisher : "google",
            ModelPath = config.TryGetValue("ModelPath", out var modelPath) ? modelPath : null,
            CachedContent = config.TryGetValue("CachedContent", out var cachedContent) ? cachedContent : null,
            SafetySettings = SafetySettingDescriptor.ParseList(config.TryGetValue("SafetySettings", out var safetySettings) ? safetySettings : null),
            DefaultThinkingLevel = config.TryGetValue("DefaultThinkingLevel", out var thinkingLevel) && !string.IsNullOrWhiteSpace(thinkingLevel) ? thinkingLevel.Trim() : null
        };
        // The application default credentials go to this endpoint, so it is checked before the client is built.
        VertexAIEndpointPolicy.Validate(options, hostPolicy?.Value);
        GoogleHostCredentials.Require((hostPolicy?.Value ?? new GoogleVertexHostPolicy()).AllowHostCredentials, GoogleVertexHostPolicy.ConfigurationSection);
        return new VertexAIChatClient(options);
    }
}
