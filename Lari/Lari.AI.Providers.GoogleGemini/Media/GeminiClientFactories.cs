using Lari.AI.Core.Generation.Ports;
using Lari.AI.Providers.GoogleGemini.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Lari.AI.Providers.GoogleGemini.Media;

/// <summary>
/// Builds the Gemini image client (generation and editing) from the tenant's module parameters. Reach editing with
/// <c>client as IImageEditingClient</c>.
/// </summary>
public sealed class GeminiImageClientFactory(
    IHttpClientFactory httpClientFactory,
    IOptions<GeminiHostPolicy>? hostPolicy = null,
    ILogger<GeminiImageClientFactory>? logger = null) : IImageGenerationClientFactory
{
    /// <summary>Module name served by this factory: <c>google-gemini-media</c>.</summary>
    public string ModuleName => GeminiOptions.ModuleName;

    /// <inheritdoc/>
    /// <remarks>The options are built under the host policy (ceilings lowered, <c>BaseUrl</c> checked against the host list); a missing <c>ApiKey</c> or an invalid value throws a <see cref="Lari.AI.Core.Shared.Errors.LariException"/> of category <see cref="Lari.AI.Core.Shared.Errors.LariErrorCategory.InvalidRequest"/>, and a <c>BaseUrl</c> outside the host list throws <see cref="ArgumentException"/>. <paramref name="moduleName"/> is not checked.</remarks>
    public IImageGenerationClient CreateClient(string moduleName, IReadOnlyDictionary<string, string> config)
        => new GeminiImageClient(
            GeminiOptionsBuilder.Build(config, hostPolicy?.Value),
            httpClientFactory.CreateClient(GeminiMediaServiceExtensions.HttpClientName),
            logger);
}

/// <summary>
/// Builds the Gemini Omni video client from the tenant's module parameters. It is registered as
/// <see cref="IVideoGenerationClientFactory"/>; reach image to video with <c>client as IImageToVideoGenerationClient</c> and
/// background renders with <c>client as IAsyncGenerationClient&lt;VideoGenerationRequest, VideoGenerationResult&gt;</c>.
/// </summary>
public sealed class GeminiVideoClientFactory(
    IHttpClientFactory httpClientFactory,
    IOptions<GeminiHostPolicy>? hostPolicy = null) : IVideoGenerationClientFactory
{
    /// <summary>Module name served by this factory: <c>google-gemini-media</c>.</summary>
    public string ModuleName => GeminiOptions.ModuleName;

    /// <inheritdoc/>
    /// <remarks>The options are built under the host policy (ceilings lowered, <c>BaseUrl</c> checked against the host list); a missing <c>ApiKey</c> or an invalid value throws a <see cref="Lari.AI.Core.Shared.Errors.LariException"/> of category <see cref="Lari.AI.Core.Shared.Errors.LariErrorCategory.InvalidRequest"/>, and a <c>BaseUrl</c> outside the host list throws <see cref="ArgumentException"/>. <paramref name="moduleName"/> is not checked.</remarks>
    public IVideoGenerationClient CreateClient(string moduleName, IReadOnlyDictionary<string, string> config)
        => new GeminiVideoClient(
            GeminiOptionsBuilder.Build(config, hostPolicy?.Value),
            httpClientFactory.CreateClient(GeminiMediaServiceExtensions.HttpClientName));
}

/// <summary>
/// Builds the Gemini speech client (text to speech through the Interactions API) from the tenant's module parameters. It is
/// registered as <see cref="ISpeechSynthesisClientFactory"/> for <c>google-gemini-media</c>.
/// </summary>
public sealed class GeminiSpeechClientFactory(
    IHttpClientFactory httpClientFactory,
    IOptions<GeminiHostPolicy>? hostPolicy = null,
    ILogger<GeminiSpeechClientFactory>? logger = null) : ISpeechSynthesisClientFactory
{
    /// <summary>Module name served by this factory: <c>google-gemini-media</c>.</summary>
    public string ModuleName => GeminiOptions.ModuleName;

    /// <inheritdoc/>
    /// <remarks>The options are built under the host policy (ceilings lowered, <c>BaseUrl</c> checked against the host list); a missing <c>ApiKey</c> or an invalid value throws a <see cref="Lari.AI.Core.Shared.Errors.LariException"/> of category <see cref="Lari.AI.Core.Shared.Errors.LariErrorCategory.InvalidRequest"/>, and a <c>BaseUrl</c> outside the host list throws <see cref="ArgumentException"/>. <paramref name="moduleName"/> is not checked.</remarks>
    public ISpeechSynthesisClient CreateClient(string moduleName, IReadOnlyDictionary<string, string> config)
        => new GeminiSpeechClient(
            GeminiOptionsBuilder.Build(config, hostPolicy?.Value),
            httpClientFactory.CreateClient(GeminiMediaServiceExtensions.HttpClientName),
            logger);
}
