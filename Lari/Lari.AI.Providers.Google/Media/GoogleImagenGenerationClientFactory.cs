using Lari.AI.Core.Shared.Errors;
using Lari.AI.Core.Generation.Ports;
using Lari.AI.Core.Providers.Domain;
using Lari.AI.Providers.Google.Configuration;
using Microsoft.Extensions.Options;

namespace Lari.AI.Providers.Google.Media;

/// <summary>Creates <see cref="GoogleImagenGenerationClient"/> instances for the <c>google-media</c> module from per-tenant configuration.</summary>
/// <param name="httpClientFactory">Source of the named <c>lari-google-media</c> HTTP client (redirects disabled).</param>
/// <param name="hostPolicy">Operator host list that a tenant <c>BaseUrl</c> must satisfy; the default (<c>googleapis.com</c>) is used when <see langword="null"/>.</param>
public sealed class GoogleImagenGenerationClientFactory(
    IHttpClientFactory httpClientFactory,
    IOptions<GoogleMediaHostPolicy>? hostPolicy = null) : IImageGenerationClientFactory
{
    /// <summary>Module name served by this factory: <c>google-media</c>.</summary>
    public string ModuleName => "google-media";

    /// <inheritdoc/>
    /// <remarks><c>ProjectId</c> is required (a <see cref="LariException"/> of category <see cref="LariErrorCategory.InvalidRequest"/> that names the parameter when missing); a <c>BaseUrl</c> outside the operator host list is rejected with an <see cref="ArgumentException"/> before any credential is requested.</remarks>
    public IImageGenerationClient CreateClient(string moduleName, IReadOnlyDictionary<string, string> config)
    {
        var options = BuildOptions(config, hostPolicy?.Value);
        var tokens = GoogleImagenGenerationClientFactory.Tokens(config, hostPolicy?.Value);
        return new GoogleImagenGenerationClient(
            options,
            httpClientFactory.CreateClient(GoogleMediaHostPolicy.HttpClientName),
            tokens);
    }

    /// <summary>The tenant's own service account key when it saved one; otherwise the host credential, only when the operator lends it.</summary>
    internal static IGoogleAccessTokenProvider Tokens(IReadOnlyDictionary<string, string> config, GoogleMediaHostPolicy? policy)
    {
        if (config.TryGetValue(GoogleServiceAccountTokenProvider.ParameterName, out var key) && !string.IsNullOrWhiteSpace(key))
        {
            return GoogleServiceAccountTokenProvider.Create(key);
        }

        GoogleHostCredentials.Require((policy ?? new GoogleMediaHostPolicy()).AllowHostCredentials, GoogleMediaHostPolicy.ConfigurationSection);
        return new GoogleAccessTokenProvider();
    }

    /// <summary>
    /// Builds the options of one tenant. The base URL receives an ADC bearer token, so it must be an https URL on a host of
    /// the operator list; the check runs before any credential is requested.
    /// </summary>
    internal static GoogleMediaOptions BuildOptions(IReadOnlyDictionary<string, string> config, GoogleMediaHostPolicy? policy = null)
    {
        var options = new GoogleMediaOptions
        {
            ProjectId = Required(config, "ProjectId"),
            Location = Value(config, "Location", "us-central1"),
            ImagenModel = Value(config, "ImagenModel", string.Empty),
            ImagenEditModel = Value(config, "ImagenEditModel", string.Empty),
            VideoModel = Value(config, "VideoModel", string.Empty),
            VideoResolution = Resolution(config, "VideoResolution", GoogleMediaOptions.DefaultVideoResolution),
            BaseUrl = Value(config, "BaseUrl", "https://aiplatform.googleapis.com"),
            TimeoutSeconds = Math.Min(Positive(config, "TimeoutSeconds", 900), GoogleMediaOptions.MaxTimeoutSeconds),
            PollIntervalSeconds = Math.Min(Positive(config, "PollIntervalSeconds", 5), GoogleMediaOptions.MaxPollIntervalSeconds),
            MaxPollAttempts = Math.Min(Positive(config, "MaxPollAttempts", 180), GoogleMediaOptions.MaxPollAttemptsLimit),
            MaxDownloadBytes = Math.Min(PositiveLong(config, "MaxDownloadBytes", GoogleMediaOptions.DefaultMaxDownloadBytes), GoogleMediaOptions.MaxDownloadBytesLimit)
        };
        ProviderEndpointPolicy.Validate(options.BaseUrl, (policy ?? new GoogleMediaHostPolicy()).AllowedBaseHosts, "Google media");
        return options;
    }

    // 720p, 1080p or 4k (any case); an absent or unknown value keeps the default.
    private static string Resolution(IReadOnlyDictionary<string, string> config, string key, string fallback)
        => config.TryGetValue(key, out var value) && NormalizeResolution(value) is { } resolution ? resolution : fallback;

    internal static string? NormalizeResolution(string? value)
        => value?.Trim().ToLowerInvariant() switch { "720p" => "720p", "1080p" => "1080p", "4k" => "4k", _ => null };

    private static long PositiveLong(IReadOnlyDictionary<string, string> config, string key, long fallback)
        => config.TryGetValue(key, out var value) && long.TryParse(value, out var parsed) && parsed > 0 ? parsed : fallback;

    private static string Required(IReadOnlyDictionary<string, string> config, string key)
        => config.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value)
            ? value
            : throw new LariException(LariErrorCategory.InvalidRequest, $"The Google media module requires the '{key}' parameter.");

    private static string Value(IReadOnlyDictionary<string, string> config, string key, string fallback)
        => config.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value) ? value : fallback;

    private static int Positive(IReadOnlyDictionary<string, string> config, string key, int fallback)
        => config.TryGetValue(key, out var value) && int.TryParse(value, out var parsed) && parsed > 0 ? parsed : fallback;
}
