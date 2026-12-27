using Google.Cloud.AIPlatform.V1;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Providers.Google.Configuration;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;

namespace Lari.AI.Providers.Google.Embeddings;

/// <summary>
/// Factory that creates <see cref="VertexAIEmbeddingGenerator"/> instances for
/// the "google" module using per-tenant configuration values. <c>ProjectId</c> is required (a missing or blank value throws a
/// <see cref="LariException"/> of category <see cref="LariErrorCategory.InvalidRequest"/> that names the setting); the other parameters fall back to their defaults. An optional client is accepted so tests can
/// avoid building a live <see cref="PredictionServiceClient"/> (no network).
/// </summary>
public sealed class VertexAIEmbeddingGeneratorFactory : IEmbeddingGeneratorFactory
{
    private readonly PredictionServiceClient? _clientOverride;
    private readonly IOptions<GoogleVertexHostPolicy>? _hostPolicy;

    /// <summary>Creates the factory.</summary>
    /// <param name="clientOverride">Prediction client handed to every generator instead of a freshly built one (tests).</param>
    /// <param name="hostPolicy">Operator list of allowed API endpoints; the default (<c>googleapis.com</c>) is used when <see langword="null"/>.</param>
    public VertexAIEmbeddingGeneratorFactory(
        PredictionServiceClient? clientOverride = null,
        IOptions<GoogleVertexHostPolicy>? hostPolicy = null)
    {
        _clientOverride = clientOverride;
        _hostPolicy = hostPolicy;
    }

    /// <summary>Module name served by this factory: <c>google</c>.</summary>
    public string ModuleName => "google";

    /// <inheritdoc/>
    /// <remarks>Reads <c>ProjectId</c> (required; a missing or blank value throws a <see cref="LariException"/> that names it), <c>Location</c>, <c>ModelId</c>, <c>EmbedModel</c> and <c>ApiEndpoint</c>, then checks the endpoint against the host policy before the client is built.</remarks>
    public IEmbeddingGenerator<string, Embedding<float>> CreateGenerator(
        string moduleName,
        IReadOnlyDictionary<string, string> config)
    {
        var options = new VertexAIOptions
        {
            // A missing project fails here with an error that names the setting.
            ProjectId = config.TryGetValue("ProjectId", out var projectId) && !string.IsNullOrWhiteSpace(projectId)
                ? projectId
                : throw new LariException(LariErrorCategory.InvalidRequest, "Vertex AI requires the 'ProjectId' configuration value."),
            Location = config.TryGetValue("Location", out var location) ? location : "us-central1",
            ModelId = config.TryGetValue("ModelId", out var modelId) ? modelId : VertexAIOptions.DefaultModelId,
            EmbedModel = config.TryGetValue("EmbedModel", out var embedModel) ? embedModel : VertexAIOptions.DefaultEmbedModel,
            ApiEndpoint = config.TryGetValue("ApiEndpoint", out var apiEndpoint) ? apiEndpoint : null
        };
        // The application default credentials go to this endpoint, so it is checked before the client is built.
        VertexAIEndpointPolicy.Validate(options, _hostPolicy?.Value);
        if (_clientOverride is null)
        {
            GoogleHostCredentials.Require((_hostPolicy?.Value ?? new GoogleVertexHostPolicy()).AllowHostCredentials, GoogleVertexHostPolicy.ConfigurationSection);
        }

        return new VertexAIEmbeddingGenerator(options, _clientOverride);
    }
}
