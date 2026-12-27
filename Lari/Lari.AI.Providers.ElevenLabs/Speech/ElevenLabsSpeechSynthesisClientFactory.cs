using Lari.AI.Core.Shared.Errors;
using Lari.AI.Core.Generation.Download;
using Lari.AI.Core.Generation.Ports;
using Lari.AI.Core.Providers.Domain;
using Lari.AI.Providers.ElevenLabs.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Lari.AI.Providers.ElevenLabs.Speech;

/// <summary>Builds the ElevenLabs speech client from the tenant's module parameters.</summary>
public sealed class ElevenLabsSpeechSynthesisClientFactory(
    IHttpClientFactory httpClientFactory,
    IOptions<ElevenLabsHostPolicy>? hostPolicy = null) : ISpeechSynthesisClientFactory
{
    /// <inheritdoc />
    public string ModuleName => ElevenLabsMediaServiceExtensions.ModuleName;

    /// <inheritdoc />
    /// <remarks>
    /// Throws a <see cref="LariException"/> of category <see cref="LariErrorCategory.InvalidRequest"/> that names the parameter when <c>ApiKey</c> is missing, and an <see cref="ArgumentException"/> when the BaseUrl is not an https URL on an allowed host.
    /// </remarks>
    public ISpeechSynthesisClient CreateClient(string moduleName, IReadOnlyDictionary<string, string> config)
    {
        return new ElevenLabsSpeechSynthesisClient(
            BuildOptions(config, hostPolicy?.Value), httpClientFactory.CreateClient(ElevenLabsMediaServiceExtensions.HttpClientName));
    }

    /// <summary>
    /// Builds the options of one tenant. The host list comes from <paramref name="policy"/> (the operator); a tenant
    /// <c>AllowedBaseHosts</c> value can only narrow it.
    /// </summary>
    internal static ElevenLabsOptions BuildOptions(IReadOnlyDictionary<string, string> config, ElevenLabsHostPolicy? policy = null)
    {
        policy ??= new ElevenLabsHostPolicy();
        var options = new ElevenLabsOptions
        {
            ApiKey = ModuleConfigReader.Required(config, "ApiKey"),
            BaseUrl = ModuleConfigReader.Value(config, "BaseUrl", ElevenLabsOptions.DefaultBaseUrl),
            ModelId = ModuleConfigReader.Value(config, "ModelId", ElevenLabsOptions.DefaultModelId),
            DefaultVoiceId = ModuleConfigReader.Value(config, "DefaultVoiceId", string.Empty),
            OutputFormat = ModuleConfigReader.Value(config, "OutputFormat", ElevenLabsOptions.DefaultOutputFormat),
            DesignModelId = ModuleConfigReader.Value(config, "DesignModelId", ElevenLabsOptions.DefaultDesignModelId),
            DesignOutputFormat = ModuleConfigReader.Value(config, "DesignOutputFormat", ElevenLabsOptions.DefaultOutputFormat),
            Stability = ModuleConfigReader.Number(config, "Stability", 0.55),
            SimilarityBoost = ModuleConfigReader.Number(config, "SimilarityBoost", 0.75),
            Style = ModuleConfigReader.Number(config, "Style", 0.0),
            Speed = ModuleConfigReader.Number(config, "Speed", 1.0),
            ApplyTextNormalization = ModuleConfigReader.Value(config, "ApplyTextNormalization", "auto"),
            MaxTextCharacters = ModuleConfigReader.Positive(config, "MaxTextCharacters", 10000),
            TimeoutSeconds = ModuleConfigReader.Positive(config, "TimeoutSeconds", 120),
            MaxRetryAfterSeconds = ModuleConfigReader.Positive(config, "MaxRetryAfterSeconds", 60),
            MaxRetries = ModuleConfigReader.NonNegative(config, "MaxRetries", 3),
            RetryBaseDelaySeconds = ModuleConfigReader.NonNegative(config, "RetryBaseDelaySeconds", 2),
            ZeroRetention = ModuleConfigReader.Flag(config, "ZeroRetention", false),
            MaxResponseBytes = ModuleConfigReader.PositiveLong(config, "MaxResponseBytes", ElevenLabsOptions.DefaultMaxResponseBytes),
            AllowedBaseHosts = SafeMediaHostPolicy.Narrow(
                policy.AllowedBaseHosts,
                config.TryGetValue("AllowedBaseHosts", out var hosts) ? SafeMediaHostPolicy.Parse(hosts) : [])
        };
        ValidateBaseUrl(options);
        return options;
    }

    /// <summary>The base URL must be an absolute https URL on an allowed host (exact name or a subdomain).</summary>
    private static void ValidateBaseUrl(ElevenLabsOptions options)
        => ProviderEndpointPolicy.Validate(options.BaseUrl, options.AllowedBaseHosts, "ElevenLabs");
}
