using System.Globalization;
using Lari.AI.Core.Providers.Domain;

namespace Lari.AI.Providers.VoiceStudio.Configuration;

internal static class VoiceStudioConfigReader
{
    public static VoiceStudioOptions Build(IReadOnlyDictionary<string, string> config, VoiceStudioHostPolicy? hostPolicy = null)
    {
        var options = new VoiceStudioOptions
        {
            BaseUrl = Value(config, "BaseUrl", VoiceStudioOptions.DefaultBaseUrl),
            ApiKey = Value(config, "ApiKey", string.Empty),
            ModelId = Value(config, "ModelId", VoiceStudioOptions.DefaultModelId),
            OutputFormat = Value(config, "OutputFormat", VoiceStudioOptions.DefaultOutputFormat),
            TimeoutSeconds = Positive(config, "TimeoutSeconds", VoiceStudioOptions.DefaultTimeoutSeconds),
            MaxTextCharacters = Positive(config, "MaxTextCharacters", VoiceStudioOptions.DefaultMaxTextCharacters),
            MaxRequestBytes = PositiveLong(config, "MaxRequestBytes", VoiceStudioOptions.DefaultMaxAudioBytes),
            MaxResponseBytes = PositiveLong(config, "MaxResponseBytes", VoiceStudioOptions.DefaultMaxAudioBytes)
        };
        Validate(options, hostPolicy ?? new VoiceStudioHostPolicy());
        return options;
    }

    private static void Validate(VoiceStudioOptions options, VoiceStudioHostPolicy policy)
    {
        ValidateBaseUrl(options.BaseUrl, policy);

        if (options.TimeoutSeconds <= 0 || options.MaxTextCharacters <= 0
            || options.MaxRequestBytes <= 0 || options.MaxResponseBytes <= 0)
        {
            throw new ArgumentException("VoiceStudio timeout and size limits must be positive.", nameof(options));
        }

        if (!IsSupportedOutputFormat(options.OutputFormat))
        {
            throw new ArgumentException("VoiceStudio OutputFormat must be mp3, opus, aac, flac, wav or pcm.", nameof(options));
        }
    }

    /// <summary>
    /// The base URL must be an https URL on an operator-listed host (exact name or subdomain). An http URL is accepted
    /// only for a loopback host listed by its exact name when the operator sets AllowInsecureLoopback. A rejection
    /// throws ArgumentException naming the provider and host, never the API key.
    /// </summary>
    private static void ValidateBaseUrl(string baseUrl, VoiceStudioHostPolicy policy)
    {
        var candidate = baseUrl;
        if (policy.AllowInsecureLoopback
            && Uri.TryCreate(candidate, UriKind.Absolute, out var parsed)
            && parsed.Scheme == Uri.UriSchemeHttp
            && IsLoopbackHost(parsed))
        {
            candidate = new UriBuilder(parsed) { Scheme = Uri.UriSchemeHttps, Port = -1 }.Uri.ToString();
        }

        ProviderEndpointPolicy.Validate(candidate, policy.AllowedBaseHosts, "VoiceStudio");
    }

    private static bool IsLoopbackHost(Uri uri)
        => uri.IsLoopback
            || uri.IdnHost.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || uri.IdnHost.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase);

    public static bool IsSupportedOutputFormat(string value)
        => new[] { "mp3", "opus", "aac", "flac", "wav", "pcm" }
            .Contains(value, StringComparer.OrdinalIgnoreCase);

    private static string Value(IReadOnlyDictionary<string, string> config, string key, string fallback)
        => config.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value) ? value.Trim() : fallback;

    private static int Positive(IReadOnlyDictionary<string, string> config, string key, int fallback)
        => config.TryGetValue(key, out var value)
            && int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            && parsed > 0 ? parsed : fallback;

    private static long PositiveLong(IReadOnlyDictionary<string, string> config, string key, long fallback)
        => config.TryGetValue(key, out var value)
            && long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            && parsed > 0 ? parsed : fallback;
}
