using System.Globalization;
using Lari.AI.Core.Generation.Download;
using Lari.AI.Core.Generation.Ports;
using Lari.AI.Core.Providers.Domain;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Providers.OpenAI.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Lari.AI.Providers.OpenAI.Transcription;

/// <summary>Builds the OpenAI-compatible transcription client from the tenant's module parameters.</summary>
public sealed class OpenAITranscriptionClientFactory(
    IHttpClientFactory httpClientFactory,
    IOptions<OpenAITranscriptionHostPolicy>? hostPolicy = null) : ITranscriptionClientFactory
{
    /// <summary>Module name served by this factory: <c>openai-transcription</c>.</summary>
    public string ModuleName => OpenAITranscriptionOptions.ModuleName;

    /// <inheritdoc/>
    /// <remarks>Builds the options with <c>BuildOptions</c> under the host policy: <c>ApiKey</c> is required (a <see cref="LariException"/> of category <see cref="LariErrorCategory.InvalidRequest"/> that names the parameter), numeric values are lowered to the host ceilings and the <c>BaseUrl</c> must be on the narrowed host list (<see cref="ArgumentException"/> on a rejection).</remarks>
    public ITranscriptionClient CreateClient(string moduleName, IReadOnlyDictionary<string, string> config)
        => new OpenAITranscriptionClient(
            BuildOptions(config, hostPolicy?.Value), httpClientFactory.CreateClient(OpenAIMediaServiceExtensions.TranscriptionHttpClientName));

    /// <summary>Builds the options of one tenant; the host list and the limits come from <paramref name="policy"/> and a tenant value can only narrow or lower them.</summary>
    internal static OpenAITranscriptionOptions BuildOptions(IReadOnlyDictionary<string, string> config, OpenAITranscriptionHostPolicy? policy = null)
    {
        policy ??= new OpenAITranscriptionHostPolicy();
        var options = new OpenAITranscriptionOptions
        {
            ApiKey = config.TryGetValue("ApiKey", out var key) && !string.IsNullOrWhiteSpace(key)
                ? key.Trim()
                : throw new LariException(LariErrorCategory.InvalidRequest, "The OpenAI transcription module requires the 'ApiKey' parameter."),
            BaseUrl = Text(config, "BaseUrl", OpenAIOptions.DefaultBaseUrl),
            Model = Text(config, "Model", OpenAITranscriptionOptions.DefaultModel),
            TimeoutSeconds = (int)Math.Min(Positive(config, "TimeoutSeconds", 300), Math.Max(1, policy.MaxTimeoutSeconds)),
            MaxAudioBytes = Math.Min(Positive(config, "MaxAudioBytes", OpenAITranscriptionOptions.DefaultMaxAudioBytes), Math.Max(1, policy.MaxAudioBytes)),
            MaxResponseBytes = Math.Min(Positive(config, "MaxResponseBytes", OpenAITranscriptionOptions.DefaultMaxResponseBytes), Math.Max(1, policy.MaxResponseBytes)),
            AllowedBaseHosts = SafeMediaHostPolicy.Narrow(
                policy.AllowedBaseHosts,
                config.TryGetValue("AllowedBaseHosts", out var hosts) ? SafeMediaHostPolicy.Parse(hosts) : [])
        };
        ProviderEndpointPolicy.Validate(options.BaseUrl, options.AllowedBaseHosts, "transcription");
        return options;
    }

    private static string Text(IReadOnlyDictionary<string, string> config, string key, string fallback)
        => config.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value) ? value.Trim() : fallback;

    private static long Positive(IReadOnlyDictionary<string, string> config, string key, long fallback)
        => config.TryGetValue(key, out var value)
            && long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed > 0
                ? parsed
                : fallback;
}
