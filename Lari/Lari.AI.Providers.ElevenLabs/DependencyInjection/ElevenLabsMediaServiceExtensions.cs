using Lari.AI.Core.Generation.Ports;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Providers.Domain;
using Lari.AI.Providers.ElevenLabs.Configuration;
using Lari.AI.Providers.ElevenLabs.Speech;
using Lari.AI.Providers.ElevenLabs.VoiceDesign;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Dependency injection entry point of the ElevenLabs speech and voice design provider (<see cref="AddElevenLabs"/>).</summary>
public static class ElevenLabsMediaServiceExtensions
{
    /// <summary>Name of the module, <c>elevenlabs-media</c>.</summary>
    public const string ModuleName = "elevenlabs-media";
    /// <summary>Name of the named <see cref="HttpClient"/> of the provider. It has an infinite client timeout (the client applies <c>TimeoutSeconds</c> itself) and never follows redirects, so the API key cannot be sent to another host.</summary>
    public const string HttpClientName = "lari-elevenlabs-media";

    /// <summary>
    /// Registers the <c>elevenlabs-media</c> module: its descriptor, the options read from host configuration and the
    /// speech factory. The API key is read from <c>Modules:elevenlabs-media:ApiKey</c>, then
    /// <c>Lari:Providers:ElevenLabs:ApiKey</c>, then <c>ELEVENLABS_API_KEY</c>.
    /// </summary>
    public static IServiceCollection AddElevenLabs(this IServiceCollection services)
    {
        services.AddSingleton(new ModuleDescriptor(ModuleName, ModuleCategory.ModelProvider, "ElevenLabs Speech and Voice Design")
        {
            IsMediaOnly = true,
            Parameters =
            [
                new ModuleParameterDefinition("ApiKey", "API key", "ElevenLabs API key", IsRequired: true, IsSecret: true),
                Parameter("BaseUrl", "Base URL", "ElevenLabs API base URL", ElevenLabsOptions.DefaultBaseUrl) with { Type = ModuleParameterType.Url },
                Parameter("ModelId", "Speech model", "Text-to-speech model", ElevenLabsOptions.DefaultModelId) with { Type = ModuleParameterType.Enum, AllowedValues = [new("eleven_flash_v2_5"), new("eleven_multilingual_v2"), new("eleven_v3")], AllowCustomValue = true },
                Parameter("DefaultVoiceId", "Default voice", "Voice used when a request names none", null),
                Parameter("OutputFormat", "Output format", "Speech output format", ElevenLabsOptions.DefaultOutputFormat) with { Type = ModuleParameterType.Enum, AllowedValues = [new("mp3_44100_128")], AllowCustomValue = true, ValidationPattern = @"^[a-z0-9]+_\d+(_\d+)?$", FormatHint = "codec_samplerate[_bitrate], for example mp3_44100_128" },
                Parameter("DesignModelId", "Voice design model", "Text-to-voice design model", ElevenLabsOptions.DefaultDesignModelId) with { Type = ModuleParameterType.Enum, AllowedValues = [new("eleven_multilingual_ttv_v2")], AllowCustomValue = true },
                Parameter("DesignOutputFormat", "Design output format", "Voice design preview format", ElevenLabsOptions.DefaultOutputFormat) with { Type = ModuleParameterType.Enum, AllowedValues = [new("mp3_44100_128")], AllowCustomValue = true, ValidationPattern = @"^[a-z0-9]+_\d+(_\d+)?$", FormatHint = "codec_samplerate[_bitrate], for example mp3_44100_128" },
                Parameter("Stability", "Stability", "Voice stability, 0 to 1", "0.55") with { Type = ModuleParameterType.Decimal, Min = 0, Max = 1 },
                Parameter("SimilarityBoost", "Similarity boost", "Voice similarity boost, 0 to 1", "0.75") with { Type = ModuleParameterType.Decimal, Min = 0, Max = 1 },
                Parameter("Style", "Style", "Style exaggeration, 0 to 1", "0") with { Type = ModuleParameterType.Decimal, Min = 0, Max = 1 },
                Parameter("Speed", "Speed", "Speech speed, 0.7 to 1.2", "1") with { Type = ModuleParameterType.Decimal, Min = 0.7m, Max = 1.2m },
                Parameter("ApplyTextNormalization", "Text normalization", "auto, on or off", "auto") with { Type = ModuleParameterType.Enum, AllowedValues = [new("auto"), new("on"), new("off")] },
                Parameter("MaxTextCharacters", "Max text characters", "Longest text sent in one call", "10000") with { Type = ModuleParameterType.Int, Min = 1, Unit = "characters" },
                Parameter("TimeoutSeconds", "Timeout", "Timeout of one call, in seconds", "120") with { Type = ModuleParameterType.Int, Min = 1, Unit = "seconds" },
                Parameter("MaxRetryAfterSeconds", "Max Retry-After", "Longest Retry-After waited out before a retry; a longer one fails the call, in seconds", "60") with { Type = ModuleParameterType.Int, Min = 1, Unit = "seconds" },
                Parameter("MaxRetries", "Max retries", "Retries after a rate limit or a server error", "3") with { Type = ModuleParameterType.Int, Min = 0 },
                Parameter("RetryBaseDelaySeconds", "Retry delay", "Base delay between retries, in seconds", "2") with { Type = ModuleParameterType.Int, Min = 0, Unit = "seconds" },
                Parameter("MaxResponseBytes", "Max response bytes", "Largest audio response read, in bytes", "52428800") with { Type = ModuleParameterType.Int, Min = 1, Unit = "bytes" },
                Parameter("AllowedBaseHosts", "Allowed base hosts", "Comma-separated hosts the base URL may use (exact or subdomain); can only narrow the host operator list (Lari:Providers:ElevenLabs:AllowedBaseHosts)", "elevenlabs.io") with { Type = ModuleParameterType.List },
                Parameter("ZeroRetention", "Zero retention", "Ask ElevenLabs not to retain the text or audio of speech (enterprise accounts only; voice design is not covered)", "false") with { Type = ModuleParameterType.Bool }
            ]
        });
        services.AddOptions<ElevenLabsOptions>().Configure<IConfiguration>((options, configuration) =>
        {
            options.ApiKey = configuration["Modules:elevenlabs-media:ApiKey"]
                ?? configuration["Lari:Providers:ElevenLabs:ApiKey"]
                ?? configuration["ELEVENLABS_API_KEY"]
                ?? options.ApiKey;
            options.BaseUrl = configuration["Modules:elevenlabs-media:BaseUrl"] ?? options.BaseUrl;
            options.ModelId = configuration["Modules:elevenlabs-media:ModelId"] ?? options.ModelId;
        });
        services.AddOptions<ElevenLabsHostPolicy>().Configure<IServiceProvider>((policy, serviceProvider) =>
        {
            if (serviceProvider.GetService<IConfiguration>() is not { } configuration)
            {
                return;
            }

            var section = configuration.GetSection(ElevenLabsHostPolicy.ConfigurationSection);
            policy.AllowedBaseHosts = ProviderEndpointPolicy.ReadOperatorHosts(
                section["AllowedBaseHosts"],
                section.GetSection("AllowedBaseHosts").GetChildren().Select(child => child.Value),
                policy.AllowedBaseHosts);
        });
        // The client applies its own per-call timeout (TimeoutSeconds, tenant-configurable). A redirect is never
        // followed, so the API key cannot be sent to another host.
        services.AddHttpClient(HttpClientName, client => client.Timeout = Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });
        services.AddSingleton<ISpeechSynthesisClientFactory, ElevenLabsSpeechSynthesisClientFactory>();
        services.AddSingleton<IVoiceDesignClientFactory, ElevenLabsVoiceDesignClientFactory>();
        services.AddSingleton<Lari.AI.Core.Providers.Ports.IMediaModelCatalog, Lari.AI.Providers.ElevenLabs.Speech.ElevenLabsModelCatalog>();
        return services;
    }

    private static ModuleParameterDefinition Parameter(string name, string label, string description, string? defaultValue)
        => new(name, label, description, IsRequired: false, IsSecret: false, DefaultValue: defaultValue);
}
