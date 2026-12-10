using Lari.AI.Core.Providers.Ports;
using Lari.AI.Providers.GoogleGemini.Configuration;
using Lari.AI.Providers.GoogleGemini.Embeddings;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Lari.AI.Providers.GoogleGemini.Chat;

/// <summary>Builds the Gemini API chat client of the <c>google-gemini</c> module from the tenant's module parameters.</summary>
public sealed class GeminiChatClientFactory(
    IHttpClientFactory httpClientFactory,
    GeminiModelCatalogCache? catalogCache = null,
    IOptions<GeminiHostPolicy>? hostPolicy = null) : IChatClientFactory
{
    /// <summary>Module name served by this factory: <c>google-gemini</c>.</summary>
    public string ModuleName => GeminiOptions.ChatModuleName;

    /// <inheritdoc/>
    /// <remarks>Builds the options from the module parameters under the host policy (ceilings lowered, <c>BaseUrl</c> checked against the host list). <paramref name="moduleName"/> must be <c>google-gemini</c> (case-insensitive) or <see cref="ArgumentException"/> is thrown; a missing <c>ApiKey</c> or an invalid value throws a <see cref="Lari.AI.Core.Shared.Errors.LariException"/> of category <see cref="Lari.AI.Core.Shared.Errors.LariErrorCategory.InvalidRequest"/>, and a <c>BaseUrl</c> outside the host list throws <see cref="ArgumentException"/>.</remarks>
    public IChatClient CreateClient(string moduleName, IReadOnlyDictionary<string, string> config)
    {
        if (!string.Equals(moduleName, ModuleName, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("Unsupported provider.", nameof(moduleName));
        }

        return new GeminiChatClient(
            GeminiOptionsBuilder.Build(config, hostPolicy?.Value),
            httpClientFactory.CreateClient(GeminiChatServiceExtensions.HttpClientName),
            ownsClient: false,
            catalogCache);
    }
}

/// <summary>Builds the Gemini API embedding generator of the <c>google-gemini</c> module (<c>EmbedModel</c>, <c>EmbedDimensions</c>).</summary>
public sealed class GeminiEmbeddingGeneratorFactory(
    IHttpClientFactory httpClientFactory,
    IOptions<GeminiHostPolicy>? hostPolicy = null) : IEmbeddingGeneratorFactory
{
    /// <summary>Module name served by this factory: <c>google-gemini</c> (it shares the chat module).</summary>
    public string ModuleName => GeminiOptions.ChatModuleName;

    /// <inheritdoc/>
    /// <remarks><paramref name="moduleName"/> must be <c>google-gemini</c> (case-insensitive); other names, an invalid configuration or a missing <c>ApiKey</c> throw <see cref="ArgumentException"/>.</remarks>
    public IEmbeddingGenerator<string, Embedding<float>> CreateGenerator(string moduleName, IReadOnlyDictionary<string, string> config)
    {
        if (!string.Equals(moduleName, ModuleName, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("Unsupported provider.", nameof(moduleName));
        }

        return new GeminiEmbeddingGenerator(
            GeminiOptionsBuilder.Build(config, hostPolicy?.Value),
            httpClientFactory.CreateClient(GeminiChatServiceExtensions.HttpClientName),
            ownsClient: false);
    }
}
