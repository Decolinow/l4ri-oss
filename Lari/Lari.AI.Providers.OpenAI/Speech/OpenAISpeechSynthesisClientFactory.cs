using Lari.AI.Core.Shared.Errors;
using System.Globalization;
using Lari.AI.Core.Generation.Ports;
using Lari.AI.Providers.OpenAI.Configuration;
using Lari.AI.Core.Generation.Download;
using Lari.AI.Core.Providers.Domain;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Lari.AI.Providers.OpenAI.Speech;

/// <summary>Builds the OpenAI-compatible speech client from the tenant's module parameters.</summary>
public sealed class OpenAISpeechSynthesisClientFactory(
    IHttpClientFactory httpClientFactory,
    IOptions<OpenAISpeechHostPolicy>? hostPolicy = null) : ISpeechSynthesisClientFactory
{
    /// <summary>Module name served by this factory: <c>openai-speech</c>.</summary>
    public string ModuleName => OpenAISpeechOptions.ModuleName;

    /// <inheritdoc/>
    /// <remarks>Builds the options with <c>BuildOptions</c> under the host policy: <c>ApiKey</c> is required (a <see cref="LariException"/> of category <see cref="LariErrorCategory.InvalidRequest"/> that names the parameter), numeric values are lowered to the host ceilings and the <c>BaseUrl</c> must be on the narrowed host list (<see cref="ArgumentException"/> on a rejection).</remarks>
    public ISpeechSynthesisClient CreateClient(string moduleName, IReadOnlyDictionary<string, string> config)
        => new OpenAISpeechSynthesisClient(
            BuildOptions(config, hostPolicy?.Value), httpClientFactory.CreateClient(OpenAIMediaServiceExtensions.SpeechHttpClientName));

    /// <summary>
    /// Builds the options of one tenant. The host list and the limits come from <paramref name="policy"/>; a tenant value
    /// can only narrow the host list or lower a limit.
    /// </summary>
    internal static OpenAISpeechOptions BuildOptions(IReadOnlyDictionary<string, string> config, OpenAISpeechHostPolicy? policy = null)
    {
        policy ??= new OpenAISpeechHostPolicy();
        var options = new OpenAISpeechOptions
        {
            ApiKey = Required(config, "ApiKey"),
            BaseUrl = Value(config, "BaseUrl", OpenAIOptions.DefaultBaseUrl),
            Model = Value(config, "Model", OpenAISpeechOptions.DefaultModel),
            DefaultVoiceId = Value(config, "DefaultVoiceId", OpenAISpeechOptions.DefaultVoice),
            ResponseFormat = Value(config, "ResponseFormat", OpenAISpeechOptions.DefaultResponseFormat),
            Speed = config.TryGetValue("Speed", out var speed)
                && double.TryParse(speed, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsedSpeed)
                    ? parsedSpeed
                    : null,
            Instructions = config.TryGetValue("Instructions", out var instructions) && !string.IsNullOrWhiteSpace(instructions)
                ? instructions
                : null,
            MaxTextCharacters = Positive(config, "MaxTextCharacters", OpenAISpeechOptions.DefaultMaxTextCharacters),
            TimeoutSeconds = Math.Min(Positive(config, "TimeoutSeconds", 120), Math.Max(1, policy.MaxTimeoutSeconds)),
            MaxRetries = Math.Min(NonNegative(config, "MaxRetries", 2), Math.Max(0, policy.MaxRetries)),
            RetryBaseDelaySeconds = Math.Min(NonNegative(config, "RetryBaseDelaySeconds", 2), Math.Max(0, policy.MaxRetryBaseDelaySeconds)),
            MaxRetryAfterSeconds = Math.Max(0, policy.MaxRetryAfterSeconds),
            MaxResponseBytes = Math.Min(
                PositiveLong(config, "MaxResponseBytes", OpenAISpeechOptions.DefaultMaxResponseBytes), Math.Max(1, policy.MaxResponseBytes)),
            AllowedBaseHosts = SafeMediaHostPolicy.Narrow(
                policy.AllowedBaseHosts,
                config.TryGetValue("AllowedBaseHosts", out var hosts) ? SafeMediaHostPolicy.Parse(hosts) : [])
        };
        ValidateBaseUrl(options);
        return options;
    }

    /// <summary>The base URL must be an absolute https URL on an allowed host (exact name or a subdomain).</summary>
    private static void ValidateBaseUrl(OpenAISpeechOptions options)
        => ProviderEndpointPolicy.Validate(options.BaseUrl, options.AllowedBaseHosts, "speech");

    private static string Required(IReadOnlyDictionary<string, string> config, string key)
        => config.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value)
            ? value.Trim()
            : throw new LariException(LariErrorCategory.InvalidRequest, $"The OpenAI speech module requires the '{key}' parameter.");

    private static string Value(IReadOnlyDictionary<string, string> config, string key, string fallback)
        => config.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value) ? value.Trim() : fallback;

    private static int Positive(IReadOnlyDictionary<string, string> config, string key, int fallback)
        => config.TryGetValue(key, out var value)
            && int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed > 0
                ? parsed
                : fallback;

    private static int NonNegative(IReadOnlyDictionary<string, string> config, string key, int fallback)
        => config.TryGetValue(key, out var value)
            && int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed >= 0
                ? parsed
                : fallback;

    private static long PositiveLong(IReadOnlyDictionary<string, string> config, string key, long fallback)
        => config.TryGetValue(key, out var value)
            && long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed > 0
                ? parsed
                : fallback;
}
