using System.Globalization;
using System.Net;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Providers.LocalSpeech.Http;

namespace Lari.AI.Providers.LocalSpeech.Configuration;

internal sealed record LocalSpeechConnection(LocalSpeechOptions Options, Uri BaseUri, string? Token)
{
    public Uri Resolve(string relativePath) => new(BaseUri, relativePath);

    public override string ToString() => $"{nameof(LocalSpeechConnection)} {{ {BaseUri} }}";
}

internal static class LocalSpeechConfigReader
{
    public static LocalSpeechConnection Build(IReadOnlyDictionary<string, string> config, LocalSpeechHostPolicy? policy = null)
    {
        policy ??= new LocalSpeechHostPolicy();
        var options = new LocalSpeechOptions
        {
            BaseUrl = Value(config, "BaseUrl", LocalSpeechOptions.DefaultBaseUrl),
            DefaultVoice = Value(config, "DefaultVoice", LocalSpeechOptions.DefaultVoiceId),
            TimeoutSeconds = (int)Positive(config, "TimeoutSeconds", LocalSpeechOptions.DefaultTimeoutSeconds, int.MaxValue / 1000),
            MaxTextCharacters = (int)Positive(config, "MaxTextCharacters", LocalSpeechOptions.DefaultMaxTextCharacters, int.MaxValue),
            MaxAudioBytes = Positive(config, "MaxAudioBytes", LocalSpeechOptions.DefaultMaxAudioBytes, long.MaxValue),
            MaxResponseBytes = Positive(config, "MaxResponseBytes", LocalSpeechOptions.DefaultMaxResponseBytes, long.MaxValue)
        };

        return new LocalSpeechConnection(options, BaseUri(options.BaseUrl, policy), ReadToken(policy.TokenFile));
    }

    private static Uri BaseUri(string baseUrl, LocalSpeechHostPolicy policy)
    {
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            || uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0)
        {
            throw new ArgumentException("The LocalSpeech BaseUrl must be an http or https URL without credentials, query or fragment.");
        }

        var host = uri.IdnHost.Trim('[', ']');
        var listed = policy.AllowedBaseHosts.Any(entry => string.Equals(entry.Trim().Trim('[', ']'), host, StringComparison.OrdinalIgnoreCase));
        if (!listed || (IPAddress.TryParse(host, out var address) && !LocalSpeechHttpHandler.IsInternal(address)))
        {
            throw new ArgumentException(
                $"The LocalSpeech host '{host}' is not an internal address listed in {LocalSpeechHostPolicy.ConfigurationSection}:AllowedBaseHosts.");
        }

        return new Uri(uri.AbsoluteUri.TrimEnd('/') + "/");
    }

    private static string? ReadToken(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        try
        {
            var token = File.ReadAllText(path).Trim();
            return token.Length > 0 && !token.Any(char.IsControl)
                ? token
                : throw new LariException(LariErrorCategory.InvalidRequest, "The LocalSpeech token file is empty or not a single line.");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new LariException(LariErrorCategory.InvalidRequest, "The LocalSpeech token file cannot be read.", exception);
        }
    }

    private static string Value(IReadOnlyDictionary<string, string> config, string key, string fallback)
        => config.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value) ? value.Trim() : fallback;

    private static long Positive(IReadOnlyDictionary<string, string> config, string key, long fallback, long max)
        => config.TryGetValue(key, out var value)
            && long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            && parsed > 0 ? Math.Min(parsed, max) : fallback;
}
