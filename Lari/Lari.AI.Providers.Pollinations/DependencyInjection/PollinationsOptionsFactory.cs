using Lari.AI.Core.Providers.Domain;
using Lari.AI.Providers.Pollinations.Configuration;

namespace Lari.AI.Providers.Pollinations.DependencyInjection;

internal static class PollinationsOptionsFactory
{
    public static PollinationsOptions FromConfig(IReadOnlyDictionary<string, string> config, PollinationsHostPolicy? policy = null)
    {
        var options = new PollinationsOptions
        {
            ApiKey = Value(config, "ApiKey", string.Empty),
            BaseUrl = Value(config, "BaseUrl", PollinationsOptions.DefaultBaseUrl),
            Model = Value(config, "Model", PollinationsOptions.DefaultChatModel),
            EmbedModel = Value(config, "EmbedModel", PollinationsOptions.DefaultEmbedModel),
            ImageModel = Value(config, "ImageModel", PollinationsOptions.DefaultImageModel),
            VideoModel = Value(config, "VideoModel", PollinationsOptions.DefaultVideoModel),
            SpeechModel = Value(config, "SpeechModel", PollinationsOptions.DefaultSpeechModel),
            TextTimeoutSeconds = Positive(config, "TextTimeoutSeconds", 300),
            ImageTimeoutSeconds = Positive(config, "ImageTimeoutSeconds", 600),
            VideoTimeoutSeconds = Positive(config, "VideoTimeoutSeconds", 1200),
            AudioTimeoutSeconds = Positive(config, "AudioTimeoutSeconds", 300),
            MaxRetries = Positive(config, "MaxRetries", 3),
            RetryBaseDelaySeconds = Positive(config, "RetryBaseDelaySeconds", 2),
            // The host operator owns the list; a tenant has no value for it.
            DownloadHostAllowlist = policy?.DownloadHostAllowlist ?? PollinationsOptions.DefaultDownloadHostAllowlist
        };

        // The optional key is sent as a bearer token to this endpoint, so it must be on the operator list.
        ProviderEndpointPolicy.Validate(options.BaseUrl, (policy ?? new PollinationsHostPolicy()).AllowedBaseHosts, "Pollinations");
        return options;
    }

    private static string Value(IReadOnlyDictionary<string, string> config, string key, string fallback)
        => config.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value) ? value : fallback;

    private static int Positive(IReadOnlyDictionary<string, string> config, string key, int fallback)
        => config.TryGetValue(key, out var value) && int.TryParse(value, out var parsed) && parsed > 0
            ? parsed
            : fallback;
}
