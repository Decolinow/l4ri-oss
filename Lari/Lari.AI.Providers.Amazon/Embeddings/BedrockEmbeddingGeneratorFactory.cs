using Amazon.BedrockRuntime;
using Lari.AI.Core.Providers.Domain;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Providers.Amazon.Configuration;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;

namespace Lari.AI.Providers.Amazon.Embeddings;

/// <summary>
/// Factory that creates <see cref="BedrockEmbeddingGenerator"/> instances for
/// the "amazon" module using per-tenant configuration values. Missing/blank parameters fall back to the declared
/// defaults instead of throwing. An optional client is accepted so tests can
/// avoid constructing a real <see cref="AmazonBedrockRuntimeClient"/>.
/// </summary>
public sealed class BedrockEmbeddingGeneratorFactory : IEmbeddingGeneratorFactory
{
    private readonly AmazonBedrockRuntimeClient? _clientOverride;
    private readonly IOptions<BedrockHostPolicy>? _hostPolicy;

    /// <summary>Creates the factory.</summary>
    /// <param name="clientOverride">Runtime client handed to every generator instead of a freshly built one (tests); the generators do not dispose it.</param>
    /// <param name="hostPolicy">Operator list of hosts an <c>EndpointOverride</c> may use; the default (<c>amazonaws.com</c>, <c>amazonaws.com.cn</c>) is used when <see langword="null"/>.</param>
    public BedrockEmbeddingGeneratorFactory(
        AmazonBedrockRuntimeClient? clientOverride = null,
        IOptions<BedrockHostPolicy>? hostPolicy = null)
    {
        _clientOverride = clientOverride;
        _hostPolicy = hostPolicy;
    }

    /// <summary>Module name served by this factory: <c>amazon</c>.</summary>
    public string ModuleName => "amazon";

    /// <inheritdoc/>
    /// <remarks>
    /// Reads <c>Region</c>, <c>ModelId</c>, <c>EmbedModel</c>, <c>AccessKey</c>, <c>SecretKey</c>, <c>SessionToken</c>, <c>ProfileName</c>, <c>ApiKey</c>,
    /// <c>MaxRetries</c>, <c>Timeout</c> and <c>EndpointOverride</c> like the chat factory; missing values fall back to the defaults. An
    /// <c>EndpointOverride</c> is checked against the host policy before any credential is resolved (<see cref="ArgumentException"/> on a rejection); an inconsistent credential set or an unknown profile throws a <see cref="Lari.AI.Core.Shared.Errors.LariException"/> of category <see cref="Lari.AI.Core.Shared.Errors.LariErrorCategory.InvalidRequest"/>.
    /// </remarks>
    public IEmbeddingGenerator<string, Embedding<float>> CreateGenerator(
        string moduleName,
        IReadOnlyDictionary<string, string> config)
    {
        var options = new BedrockOptions
        {
            Region = config.TryGetValue("Region", out var region) ? region : "us-east-1",
            ModelId = config.TryGetValue("ModelId", out var modelId) ? modelId : "global.amazon.nova-2-lite-v1:0",
            EmbedModel = config.TryGetValue("EmbedModel", out var embedModel) ? embedModel : "amazon.titan-embed-text-v2:0",
            AccessKey = config.TryGetValue("AccessKey", out var accessKey) ? accessKey : null,
            SecretKey = config.TryGetValue("SecretKey", out var secretKey) ? secretKey : null,
            SessionToken = config.TryGetValue("SessionToken", out var sessionToken) ? sessionToken : null,
            ProfileName = config.TryGetValue("ProfileName", out var profileName) ? profileName : null,
            MaxRetries = config.TryGetValue("MaxRetries", out var maxRetries)
                && int.TryParse(maxRetries, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var parsedMaxRetries) ? parsedMaxRetries : null,
            Timeout = config.TryGetValue("Timeout", out var timeout)
                && TimeSpan.TryParse(timeout, System.Globalization.CultureInfo.InvariantCulture, out var parsedTimeout) ? parsedTimeout : null,
            EndpointOverride = config.TryGetValue("EndpointOverride", out var endpointOverride) ? endpointOverride : null
        };
        BedrockOptionsReader.Apply(options, name => config.TryGetValue(name, out var value) ? value : null);

        // Signed AWS requests go to this endpoint, so it is checked before any credential is resolved.
        if (!string.IsNullOrWhiteSpace(options.EndpointOverride))
        {
            ProviderEndpointPolicy.ValidateEndpointHost(
                options.EndpointOverride, (_hostPolicy?.Value ?? new BedrockHostPolicy()).AllowedEndpointHosts, "Bedrock");
        }

        if (_clientOverride is null)
        {
            (_hostPolicy?.Value ?? new BedrockHostPolicy()).RequireCredentials(options);
        }

        return new BedrockEmbeddingGenerator(options, _clientOverride);
    }
}
