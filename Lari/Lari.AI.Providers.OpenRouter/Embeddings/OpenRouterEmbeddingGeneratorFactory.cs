using Lari.AI.Core.Providers.Domain;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Providers.OpenRouter.Chat;
using Lari.AI.Providers.OpenRouter.Configuration;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;

namespace Lari.AI.Providers.OpenRouter.Embeddings;

/// <summary>
/// Factory that creates <see cref="OpenRouterEmbeddingGenerator"/> instances
/// for the "openrouter" module using per-tenant configuration values.
/// </summary>
public sealed class OpenRouterEmbeddingGeneratorFactory(
    IHttpClientFactory? httpClientFactory = null,
    IOptions<OpenRouterHostPolicy>? hostPolicy = null) : IEmbeddingGeneratorFactory
{
    /// <summary>Name of the registered <see cref="HttpClient"/> the generators use (shared with the chat factory).</summary>
    public const string HttpClientName = OpenRouterChatClientFactory.HttpClientName;

    /// <inheritdoc />
    public string ModuleName => "openrouter";

    /// <inheritdoc />
    /// <remarks>
    /// <c>ApiKey</c> is read with the indexer, so a missing key throws <see cref="KeyNotFoundException"/>. <c>Model</c> is optional,
    /// <c>EmbedModel</c> defaults to <see cref="OpenRouterOptions.DefaultEmbedModel"/>, <c>BaseUrl</c> to
    /// <see cref="OpenRouterOptions.DefaultBaseUrl"/> and <c>TimeoutSeconds</c> to 600. The base URL must be an https URL on a host of
    /// <see cref="OpenRouterHostPolicy.AllowedBaseHosts"/>, otherwise <see cref="ArgumentException"/> is thrown.
    /// </remarks>
    public IEmbeddingGenerator<string, Embedding<float>> CreateGenerator(
        string moduleName,
        IReadOnlyDictionary<string, string> config)
    {
        var options = new OpenRouterOptions
        {
            // Indexer, like the chat factory: a missing key fails here, so the tenant-aware provider can say which setting is missing.
            ApiKey = config["ApiKey"],
            Model = config.TryGetValue("Model", out var model) ? model : string.Empty,
            EmbedModel = config.TryGetValue("EmbedModel", out var embedModel) ? embedModel : OpenRouterOptions.DefaultEmbedModel,
            BaseUrl = config.TryGetValue("BaseUrl", out var baseUrl) ? baseUrl : OpenRouterOptions.DefaultBaseUrl,
            TimeoutSeconds = config.TryGetValue("TimeoutSeconds", out var timeoutSeconds)
                && int.TryParse(timeoutSeconds, out var parsedTimeoutSeconds)
                    ? parsedTimeoutSeconds
                    : 600
        };
        ProviderEndpointPolicy.Validate(
            options.BaseUrl, (hostPolicy?.Value ?? new OpenRouterHostPolicy()).AllowedBaseHosts, "OpenRouter");

        // Without an IHttpClientFactory the generator uses the shared handler, which never follows redirects.
        var httpClient = httpClientFactory?.CreateClient(HttpClientName)
            ?? new HttpClient(OpenRouterChatClient.SharedHandler, disposeHandler: false);
        return new OpenRouterEmbeddingGenerator(options, httpClient);
    }
}
