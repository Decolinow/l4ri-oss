using Lari.AI.Core.Shared.Errors;
using Lari.AI.Core.Generation.Download;
using Lari.AI.Core.Generation.Ports;
using Lari.AI.Core.Providers.Domain;
using Lari.AI.Providers.Fal.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Lari.AI.Providers.Fal.Media;

/// <summary>
/// Builds the fal client from the tenant's module parameters. It is the image-to-video factory registered as
/// <see cref="IVideoGenerationClientFactory"/>, the same port Runway uses; callers reach the capability with
/// <c>client as IImageToVideoGenerationClient</c>.
/// </summary>
public sealed class FalImageToVideoGenerationClientFactory(
    IHttpClientFactory httpClientFactory,
    IOptions<FalOptions>? hostOptions = null) : IVideoGenerationClientFactory
{
    /// <inheritdoc />
    public string ModuleName => "fal-media";

    /// <inheritdoc />
    /// <remarks>
    /// Throws a <see cref="LariException"/> of category <see cref="LariErrorCategory.InvalidRequest"/> that names the parameter when <c>ApiKey</c> is missing, and an <see cref="ArgumentException"/> when the <c>BaseUrl</c> is not an https URL on a host of
    /// <see cref="FalOptions.AllowedBaseHosts"/> (the key is sent to it). The tenant parameters are read into
    /// <see cref="FalOptions"/> with the defaults of that class; the download host list is the host operator list narrowed by the
    /// tenant value.
    /// </remarks>
    public IVideoGenerationClient CreateClient(string moduleName, IReadOnlyDictionary<string, string> config)
    {
        var options = BuildOptions(config, hostOptions?.Value.DownloadHostAllowlist, hostOptions?.Value.AllowedBaseHosts);
        return new FalKlingImageToVideoClient(options, httpClientFactory.CreateClient(FalMediaServiceExtensions.HttpClientName));
    }

    /// <summary>
    /// Builds the options of one tenant. <paramref name="operatorHosts"/> is the host-configured download allowlist; the
    /// tenant <c>DownloadHostAllowlist</c> can only narrow it. <paramref name="allowedBaseHosts"/> is the operator list the
    /// <c>BaseUrl</c> must stay in.
    /// </summary>
    internal static FalOptions BuildOptions(
        IReadOnlyDictionary<string, string> config,
        IReadOnlyList<string>? operatorHosts = null,
        IReadOnlyList<string>? allowedBaseHosts = null)
    {
        var apiKey = ModuleConfigReader.Required(config, "ApiKey");
        var baseUrl = ModuleConfigReader.Value(config, "BaseUrl", FalOptions.DefaultBaseUrl);
        var baseHosts = allowedBaseHosts ?? FalOptions.DefaultAllowedBaseHosts;
        // The endpoint receives the API key, so it is checked against the operator list before anything is built.
        ProviderEndpointPolicy.Validate(baseUrl, baseHosts, "fal");
        return new()
        {
            ApiKey = apiKey,
            BaseUrl = baseUrl,
            AllowedBaseHosts = baseHosts,
            ModelId = ModuleConfigReader.Value(config, "ModelId", FalOptions.DefaultModelId),
            NegativePrompt = ModuleConfigReader.Value(config, "NegativePrompt", FalOptions.DefaultNegativePrompt),
            GenerateAudio = ModuleConfigReader.Flag(config, "GenerateAudio", false),
            EnableSafetyChecker = ModuleConfigReader.Flag(config, "EnableSafetyChecker", true),
            PollIntervalSeconds = ModuleConfigReader.Positive(config, "PollIntervalSeconds", 3),
            MaxPollAttempts = ModuleConfigReader.Positive(config, "MaxPollAttempts", 200),
            StartTimeoutSeconds = ModuleConfigReader.Positive(config, "StartTimeoutSeconds", 600),
            TimeoutSeconds = ModuleConfigReader.Positive(config, "TimeoutSeconds", 900),
            MaxRetryAfterSeconds = ModuleConfigReader.Positive(config, "MaxRetryAfterSeconds", 60),
            MaxDurationSeconds = ModuleConfigReader.Positive(config, "MaxDurationSeconds", 10),
            DownloadHostAllowlist = SafeMediaHostPolicy.Narrow(
                operatorHosts ?? FalOptions.DefaultDownloadHostAllowlist,
                ModuleConfigReader.List(config, "DownloadHostAllowlist", [])),
            MaxDownloadBytes = ModuleConfigReader.PositiveLong(config, "MaxDownloadBytes", FalOptions.DefaultMaxDownloadBytes)
        };
    }
}
