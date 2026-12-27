using Lari.AI.Core.Shared.Errors;
using Lari.AI.Core.Generation.Download;
using Lari.AI.Core.Generation.Ports;
using Lari.AI.Core.Providers.Domain;
using Lari.AI.Providers.Runway.Configuration;
using Microsoft.Extensions.Options;

namespace Lari.AI.Providers.Runway.Video;

/// <summary>
/// Builds the Runway video client from the tenant's module parameters. The host options set the ceilings: the allowed API
/// hosts, the download host list a tenant can only narrow and the download size a tenant can only lower.
/// </summary>
/// <param name="httpClientFactory">Supplies the named <c>lari-runway-media</c> <see cref="HttpClient"/>.</param>
/// <param name="hostOptions">The host options; the defaults of <see cref="RunwayOptions"/> apply when it is <see langword="null"/>.</param>
public sealed class RunwayVideoGenerationClientFactory(
    IHttpClientFactory httpClientFactory,
    IOptions<RunwayOptions>? hostOptions = null) : IVideoGenerationClientFactory
{
    /// <inheritdoc />
    public string ModuleName => "runway-media";

    /// <inheritdoc />
    /// <remarks>
    /// Throws a <see cref="LariException"/> of category <see cref="LariErrorCategory.InvalidRequest"/> that names the parameter when <c>ApiKey</c> is missing, and an <see cref="ArgumentException"/> when the <c>BaseUrl</c> is not an https URL on an allowed API host.
    /// </remarks>
    public IVideoGenerationClient CreateClient(string moduleName, IReadOnlyDictionary<string, string> config)
        => new RunwayVideoGenerationClient(BuildOptions(config), httpClientFactory.CreateClient("lari-runway-media"));

    internal RunwayOptions BuildOptions(IReadOnlyDictionary<string, string> config)
    {
        // The host operator owns the ceiling; the tenant value can only lower it.
        var maxDownloadBytesCeiling = hostOptions?.Value.MaxDownloadBytes is > 0 and var ceiling
            ? ceiling
            : RunwayOptions.DefaultMaxDownloadBytes;
        var allowedBaseHosts = hostOptions?.Value.AllowedBaseHosts ?? RunwayOptions.DefaultAllowedBaseHosts;
        var apiKey = Required(config, "ApiKey");
        var baseUrl = Value(config, "BaseUrl", RunwayOptions.DefaultBaseUrl);
        // The endpoint receives the API key, so it is checked against the operator list before anything is built.
        ProviderEndpointPolicy.Validate(baseUrl, allowedBaseHosts, "Runway");
        return new RunwayOptions
        {
            ApiKey = apiKey,
            BaseUrl = baseUrl,
            AllowedBaseHosts = allowedBaseHosts,
            Model = Value(config, "Model", RunwayOptions.DefaultModel),
            ApiVersion = Value(config, "ApiVersion", RunwayOptions.DefaultApiVersion),
            TimeoutSeconds = Positive(config, "TimeoutSeconds", 900),
            DownloadTimeoutSeconds = Positive(config, "DownloadTimeoutSeconds", 300),
            PollIntervalSeconds = Positive(config, "PollIntervalSeconds", 5),
            MaxPollAttempts = Positive(config, "MaxPollAttempts", 180),
            // The host operator owns the list; the tenant value can only narrow it.
            DownloadHostAllowlist = SafeMediaHostPolicy.Narrow(
                hostOptions?.Value.DownloadHostAllowlist ?? RunwayOptions.DefaultDownloadHostAllowlist,
                HostList(config, "DownloadHostAllowlist")),
            MaxDownloadBytes = Math.Min(maxDownloadBytesCeiling, PositiveLong(config, "MaxDownloadBytes", maxDownloadBytesCeiling))
        };
    }

    private static string Required(IReadOnlyDictionary<string, string> config, string key)
        => config.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value)
            ? value
            : throw new LariException(LariErrorCategory.InvalidRequest, $"The Runway module requires the '{key}' parameter.");

    private static string Value(IReadOnlyDictionary<string, string> config, string key, string fallback)
        => config.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value) ? value : fallback;

    private static int Positive(IReadOnlyDictionary<string, string> config, string key, int fallback)
        => config.TryGetValue(key, out var value) && int.TryParse(value, out var parsed) && parsed > 0 ? parsed : fallback;

    private static long PositiveLong(IReadOnlyDictionary<string, string> config, string key, long fallback)
        => config.TryGetValue(key, out var value) && long.TryParse(value, out var parsed) && parsed > 0 ? parsed : fallback;

    private static IReadOnlyList<string> HostList(IReadOnlyDictionary<string, string> config, string key)
        => config.TryGetValue(key, out var value) ? SafeMediaHostPolicy.Parse(value) : [];
}
