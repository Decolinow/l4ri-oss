using Lari.AI.Core.Providers.Domain;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Providers.ZAI.Chat;
using Lari.AI.Providers.ZAI.Configuration;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;

namespace Lari.AI.Providers.ZAI.Embeddings;

/// <summary>
/// Factory that creates <see cref="ZAIEmbeddingGenerator"/> instances for the
/// "zai" module using per-tenant configuration values.
/// Missing/blank parameters fall back to the declared defaults instead of
/// throwing.
/// </summary>
public sealed class ZAIEmbeddingGeneratorFactory(
    IHttpClientFactory? httpClientFactory = null,
    IOptions<ZAIHostPolicy>? hostPolicy = null) : IEmbeddingGeneratorFactory
{
    /// <summary>Name of the registered <see cref="HttpClient"/> the generators use (shared with the chat factory).</summary>
    public const string HttpClientName = ZAIChatClientFactory.HttpClientName;

    /// <inheritdoc />
    public string ModuleName => "zai";

    /// <inheritdoc />
    /// <remarks>
    /// <c>ApiKey</c> is read with the indexer, so a missing key throws <see cref="KeyNotFoundException"/>. <c>Model</c> and
    /// <c>EmbedModel</c> are optional (empty when absent) and <c>BaseUrl</c> defaults to <see cref="ZAIOptions.DefaultBaseUrl"/>. The
    /// base URL must be an https URL on a host of <see cref="ZAIHostPolicy.AllowedBaseHosts"/>, otherwise
    /// <see cref="ArgumentException"/> is thrown.
    /// </remarks>
    public IEmbeddingGenerator<string, Embedding<float>> CreateGenerator(
        string moduleName,
        IReadOnlyDictionary<string, string> config)
    {
        var options = new ZAIOptions
        {
            // Indexer, like the chat factory: a missing key fails here, so the tenant-aware provider can say which setting is missing.
            ApiKey = config["ApiKey"],
            Model = config.TryGetValue("Model", out var model) ? model : string.Empty,
            EmbeddingModel = config.TryGetValue("EmbedModel", out var embedModel) ? embedModel : string.Empty,
            BaseUrl = config.TryGetValue("BaseUrl", out var baseUrl) ? baseUrl : ZAIOptions.DefaultBaseUrl
        };
        ProviderEndpointPolicy.Validate(
            options.BaseUrl, (hostPolicy?.Value ?? new ZAIHostPolicy()).AllowedBaseHosts, "Z.AI");

        // Without an IHttpClientFactory the generator uses the shared handler, which never follows redirects.
        var httpClient = httpClientFactory?.CreateClient(HttpClientName)
            ?? new HttpClient(ZAIChatClient.SharedHandler, disposeHandler: false);
        return new ZAIEmbeddingGenerator(options, httpClient);
    }
}
