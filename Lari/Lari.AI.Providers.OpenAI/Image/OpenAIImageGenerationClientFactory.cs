using Lari.AI.Core.Shared.Errors;
using Lari.AI.Core.Generation.Download;
using Lari.AI.Core.Generation.Ports;
using Lari.AI.Core.Providers.Domain;
using Lari.AI.Providers.OpenAI.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using System.Net.Http;

namespace Lari.AI.Providers.OpenAI.Image;

/// <summary>
/// Builds the OpenAI image client of one tenant. The key comes from the resolved module parameters and, when they have
/// none, from the host <see cref="OpenAIOptions"/> (so <c>OPENAI_API_KEY</c> works for tenant clients too). The base URL
/// must be an https URL on a host the operator lists (<see cref="OpenAIImageHostPolicy"/>); a tenant can only narrow
/// that list or lower the timeout.
/// </summary>
public sealed class OpenAIImageGenerationClientFactory(
    IHttpClientFactory httpClientFactory,
    IOptions<OpenAIOptions>? hostOptions = null,
    IOptions<OpenAIImageHostPolicy>? hostPolicy = null) : IImageGenerationClientFactory
{
    /// <summary>Module name served by this factory: <c>openai-media</c>.</summary>
    public string ModuleName => "openai-media";

    /// <inheritdoc/>
    /// <remarks>Builds the options with <c>BuildOptions</c>: a missing key (module value, then the host options) throws a <see cref="LariException"/> of category <see cref="LariErrorCategory.InvalidRequest"/> that names the parameter, and a <c>BaseUrl</c> outside the narrowed host list is rejected with an <see cref="ArgumentException"/>.</remarks>
    public IImageGenerationClient CreateClient(string moduleName, IReadOnlyDictionary<string, string> config)
    {
        var options = BuildOptions(config, hostOptions?.Value, hostPolicy?.Value);
        return new OpenAIImageGenerationClient(options, httpClientFactory.CreateClient(OpenAIMediaServiceExtensions.ImageHttpClientName));
    }

    /// <summary>
    /// Builds the options of one tenant. Key order: the resolved module value (host pin, then tenant), then the host
    /// options fallback. The base URL host must be on the operator list; a tenant host list only narrows it.
    /// </summary>
    internal static OpenAIOptions BuildOptions(
        IReadOnlyDictionary<string, string> config, OpenAIOptions? hostOptions = null, OpenAIImageHostPolicy? policy = null)
    {
        policy ??= new OpenAIImageHostPolicy();
        var apiKey = config.TryGetValue("ApiKey", out var key) && !string.IsNullOrWhiteSpace(key)
            ? key
            : hostOptions?.ApiKey;
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new LariException(LariErrorCategory.InvalidRequest, "The OpenAI media module requires the 'ApiKey' parameter.");
        }

        var options = new OpenAIOptions
        {
            ApiKey = apiKey,
            BaseUrl = config.TryGetValue("BaseUrl", out var baseUrl) && !string.IsNullOrWhiteSpace(baseUrl)
                ? baseUrl.Trim()
                : OpenAIOptions.DefaultBaseUrl,
            ImageModel = config.TryGetValue("ImageModel", out var imageModel) && !string.IsNullOrWhiteSpace(imageModel)
                ? imageModel
                : OpenAIOptions.DefaultImageModel,
            TimeoutSeconds = Math.Min(
                ParsePositive(config, "TimeoutSeconds", hostOptions is { TimeoutSeconds: > 0 } ? hostOptions.TimeoutSeconds : 180),
                Math.Max(1, policy.MaxTimeoutSeconds))
        };

        var allowedHosts = SafeMediaHostPolicy.Narrow(
            policy.AllowedBaseHosts,
            config.TryGetValue("AllowedBaseHosts", out var hosts) ? SafeMediaHostPolicy.Parse(hosts) : []);
        ProviderEndpointPolicy.Validate(options.BaseUrl, allowedHosts, "OpenAI image");
        return options;
    }

    private static int ParsePositive(IReadOnlyDictionary<string, string> config, string key, int fallback)
        => config.TryGetValue(key, out var value) && int.TryParse(value, out var parsed) && parsed > 0
            ? parsed
            : fallback;
}
