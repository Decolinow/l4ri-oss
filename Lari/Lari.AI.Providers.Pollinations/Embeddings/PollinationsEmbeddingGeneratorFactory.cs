using Lari.AI.Core.Providers.Ports;
using Lari.AI.Providers.Pollinations.Configuration;
using Lari.AI.Providers.Pollinations.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.AI;

namespace Lari.AI.Providers.Pollinations.Embeddings;

/// <summary>Creates <see cref="PollinationsEmbeddingGenerator"/> instances for the <c>pollinations</c> module from per-tenant configuration.</summary>
/// <param name="httpClientFactory">Source of the named <c>lari-pollinations</c> HTTP client (redirects disabled).</param>
/// <param name="hostPolicy">Operator host list that a tenant <c>BaseUrl</c> must satisfy; the default list is used when <see langword="null"/>.</param>
public sealed class PollinationsEmbeddingGeneratorFactory(
    IHttpClientFactory httpClientFactory,
    IOptions<PollinationsHostPolicy>? hostPolicy = null) : IEmbeddingGeneratorFactory
{
    /// <summary>Module name served by this factory: <c>pollinations</c>.</summary>
    public string ModuleName => "pollinations";

    /// <inheritdoc/>
    /// <remarks>A <c>BaseUrl</c> outside the operator host list is rejected before the generator is created.</remarks>
    public IEmbeddingGenerator<string, Embedding<float>> CreateGenerator(
        string moduleName,
        IReadOnlyDictionary<string, string> config)
        => new PollinationsEmbeddingGenerator(
            PollinationsOptionsFactory.FromConfig(config, hostPolicy?.Value),
            httpClientFactory.CreateClient("lari-pollinations"));
}
