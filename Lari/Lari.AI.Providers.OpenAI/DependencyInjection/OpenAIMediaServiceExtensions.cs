using Lari.AI.Core.Generation.Ports;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Providers.OpenAI.Configuration;
using Lari.AI.Providers.OpenAI.Image;
using Lari.AI.Providers.OpenAI.Speech;
using Lari.AI.Providers.OpenAI.Transcription;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Dependency-injection registration of the OpenAI media modules (<c>openai-speech</c> and <c>openai-media</c>).</summary>
public static class OpenAIMediaServiceExtensions
{
    /// <summary>Name of the named HTTP client used by the speech module: <c>lari-openai-speech</c>.</summary>
    public const string SpeechHttpClientName = "lari-openai-speech";
    /// <summary>Name of the named HTTP client used by the transcription module: <c>lari-openai-transcription</c>.</summary>
    public const string TranscriptionHttpClientName = "lari-openai-transcription";
    /// <summary>Name of the named HTTP client used by the image module: <c>lari-openai-media</c>.</summary>
    public const string ImageHttpClientName = "lari-openai-media";

    /// <summary>
    /// Registers the <c>openai-speech</c> module: an OpenAI-compatible text-to-speech client (<c>/audio/speech</c>).
    /// The base URL host must be listed in <c>AllowedBaseHosts</c> (default <c>api.openai.com</c>), so pointing the module
    /// at another compatible server is an explicit choice. The host list and the limits are host policy
    /// (<c>Lari:Providers:OpenAISpeech</c>: <c>AllowedBaseHosts</c>, <c>MaxResponseBytes</c>, <c>MaxTimeoutSeconds</c>,
    /// <c>MaxRetries</c>, <c>MaxRetryBaseDelaySeconds</c>, <c>MaxRetryAfterSeconds</c>); the tenant parameters can only
    /// narrow the host list or lower a limit.
    /// </summary>
    public static IServiceCollection AddOpenAISpeech(this IServiceCollection services)
    {
        services.AddSingleton(new ModuleDescriptor(OpenAISpeechOptions.ModuleName, ModuleCategory.ModelProvider, "OpenAI-compatible Text to Speech")
        {
            IsMediaOnly = true,
            Parameters =
            [
                new ModuleParameterDefinition("ApiKey", "API key", "API key of the speech endpoint", IsRequired: true, IsSecret: true),
                SpeechParameter("BaseUrl", "Base URL", "API base URL, https only", OpenAIOptions.DefaultBaseUrl) with { Type = ModuleParameterType.Url },
                SpeechParameter("AllowedBaseHosts", "Allowed base hosts", "Comma-separated hosts the base URL may use; can only narrow the host operator list", "api.openai.com") with { Type = ModuleParameterType.List },
                SpeechParameter("Model", "Speech model", "Text-to-speech model", OpenAISpeechOptions.DefaultModel) with { Type = ModuleParameterType.Enum, AllowedValues = [new("gpt-4o-mini-tts")], AllowCustomValue = true, OptionsSource = ModuleParameterOptionsSources.ModelCatalog, ModelKind = "speech" },
                SpeechParameter("DefaultVoiceId", "Default voice", "Voice used when a request names none", OpenAISpeechOptions.DefaultVoice) with { Type = ModuleParameterType.Enum, AllowedValues = [new("alloy")], AllowCustomValue = true },
                SpeechParameter("ResponseFormat", "Response format", "mp3, opus, aac, flac, wav or pcm", OpenAISpeechOptions.DefaultResponseFormat) with { Type = ModuleParameterType.Enum, AllowedValues = [new("mp3"), new("opus"), new("aac"), new("flac"), new("wav"), new("pcm")] },
                SpeechParameter("Speed", "Speed", "Playback speed, 0.25 to 4; empty leaves the server default", null) with { Type = ModuleParameterType.Decimal, Min = 0.25m, Max = 4 },
                SpeechParameter("Instructions", "Instructions", "Style instructions for models that accept them", null),
                SpeechParameter("MaxTextCharacters", "Max text characters", "Longest text sent in one call", "4096") with { Type = ModuleParameterType.Int, Min = 1, Unit = "characters" },
                SpeechParameter("TimeoutSeconds", "Timeout", "Timeout of one call, in seconds", "120") with { Type = ModuleParameterType.Int, Min = 1, Unit = "seconds" },
                SpeechParameter("MaxRetries", "Max retries", "Retries after a rate limit or a server error", "2") with { Type = ModuleParameterType.Int, Min = 0 },
                SpeechParameter("RetryBaseDelaySeconds", "Retry delay", "Base delay between retries, in seconds", "2") with { Type = ModuleParameterType.Int, Min = 1, Unit = "seconds" },
                SpeechParameter("MaxResponseBytes", "Max response bytes", "Largest audio response read, in bytes", "26214400") with { Type = ModuleParameterType.Int, Min = 1, Unit = "bytes" }
            ]
        });
        services.AddOptions<OpenAISpeechHostPolicy>().Configure<IServiceProvider>((policy, serviceProvider) =>
        {
            if (serviceProvider.GetService<IConfiguration>() is not { } configuration)
            {
                return;
            }

            var section = configuration.GetSection(OpenAISpeechHostPolicy.ConfigurationSection);
            var hosts = Lari.AI.Core.Generation.Download.SafeMediaHostPolicy.Parse(
                section["AllowedBaseHosts"], section.GetSection("AllowedBaseHosts").GetChildren().Select(child => child.Value));
            if (hosts.Count > 0)
            {
                policy.AllowedBaseHosts = hosts;
            }

            policy.MaxResponseBytes = ReadLong(section["MaxResponseBytes"], policy.MaxResponseBytes);
            policy.MaxTimeoutSeconds = (int)ReadLong(section["MaxTimeoutSeconds"], policy.MaxTimeoutSeconds);
            policy.MaxRetries = (int)ReadLong(section["MaxRetries"], policy.MaxRetries, allowZero: true);
            policy.MaxRetryBaseDelaySeconds = (int)ReadLong(section["MaxRetryBaseDelaySeconds"], policy.MaxRetryBaseDelaySeconds, allowZero: true);
            policy.MaxRetryAfterSeconds = (int)ReadLong(section["MaxRetryAfterSeconds"], policy.MaxRetryAfterSeconds, allowZero: true);
        });

        // The client applies its own deadline (TimeoutSeconds, tenant-configurable under a host ceiling). A redirect is
        // never followed, so the API key cannot be sent to another host.
        services.AddHttpClient(SpeechHttpClientName, client => client.Timeout = Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });
        services.AddSingleton<ISpeechSynthesisClientFactory, OpenAISpeechSynthesisClientFactory>();
        services.AddSingleton<Lari.AI.Core.Providers.Ports.IMediaModelCatalog, Lari.AI.Providers.OpenAI.Models.OpenAISpeechModelCatalog>();
        return services;
    }

    /// <summary>
    /// Registers the <c>openai-transcription</c> module: an OpenAI-compatible speech-to-text client (<c>/audio/transcriptions</c>) that
    /// returns the text, the timed segments and the audio duration. The host list and the limits are host policy
    /// (<c>Lari:Providers:OpenAITranscription</c>: <c>AllowedBaseHosts</c>, <c>MaxResponseBytes</c>, <c>MaxAudioBytes</c>, <c>MaxTimeoutSeconds</c>);
    /// the tenant parameters can only narrow the host list or lower a limit. The call is paid for, so it is never retried.
    /// </summary>
    public static IServiceCollection AddOpenAITranscription(this IServiceCollection services)
    {
        services.AddSingleton(new ModuleDescriptor(OpenAITranscriptionOptions.ModuleName, ModuleCategory.ModelProvider, "OpenAI-compatible Speech to Text")
        {
            IsMediaOnly = true,
            Parameters =
            [
                new ModuleParameterDefinition("ApiKey", "API key", "API key of the transcription endpoint", IsRequired: true, IsSecret: true),
                SpeechParameter("BaseUrl", "Base URL", "API base URL, https only", OpenAIOptions.DefaultBaseUrl) with { Type = ModuleParameterType.Url },
                SpeechParameter("AllowedBaseHosts", "Allowed base hosts", "Comma-separated hosts the base URL may use; can only narrow the host operator list", "api.openai.com") with { Type = ModuleParameterType.List },
                SpeechParameter("Model", "Transcription model", "Speech-to-text model; whisper-1 is the one that returns timed segments", OpenAITranscriptionOptions.DefaultModel) with { Type = ModuleParameterType.Enum, AllowedValues = [new("whisper-1"), new("gpt-4o-mini-transcribe")], AllowCustomValue = true, OptionsSource = ModuleParameterOptionsSources.ModelCatalog, ModelKind = "transcription" },
                SpeechParameter("TimeoutSeconds", "Timeout", "Timeout of one call, in seconds", "300") with { Type = ModuleParameterType.Int, Min = 1, Unit = "seconds" },
                SpeechParameter("MaxAudioBytes", "Max audio bytes", "Largest audio file sent, in bytes", "26214400") with { Type = ModuleParameterType.Int, Min = 1, Unit = "bytes" },
                SpeechParameter("MaxResponseBytes", "Max response bytes", "Largest answer read, in bytes", "8388608") with { Type = ModuleParameterType.Int, Min = 1, Unit = "bytes" }
            ]
        });
        services.AddOptions<OpenAITranscriptionHostPolicy>().Configure<IServiceProvider>((policy, serviceProvider) =>
        {
            if (serviceProvider.GetService<IConfiguration>() is not { } configuration)
            {
                return;
            }

            var section = configuration.GetSection(OpenAITranscriptionHostPolicy.ConfigurationSection);
            var hosts = Lari.AI.Core.Generation.Download.SafeMediaHostPolicy.Parse(
                section["AllowedBaseHosts"], section.GetSection("AllowedBaseHosts").GetChildren().Select(child => child.Value));
            if (hosts.Count > 0)
            {
                policy.AllowedBaseHosts = hosts;
            }

            policy.MaxResponseBytes = ReadLong(section["MaxResponseBytes"], policy.MaxResponseBytes);
            policy.MaxAudioBytes = ReadLong(section["MaxAudioBytes"], policy.MaxAudioBytes);
            policy.MaxTimeoutSeconds = (int)ReadLong(section["MaxTimeoutSeconds"], policy.MaxTimeoutSeconds);
        });

        // The client applies its own deadline. A redirect is never followed, so the API key cannot be sent to another host.
        services.AddHttpClient(TranscriptionHttpClientName, client => client.Timeout = Timeout.InfiniteTimeSpan)
            .AddHttpMessageHandler(() => new Lari.AI.Core.Providers.Domain.TransientHttpRetryHandler())
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });
        services.AddSingleton<ITranscriptionClientFactory, OpenAITranscriptionClientFactory>();
        services.AddSingleton<Lari.AI.Core.Providers.Ports.IMediaModelCatalog, Lari.AI.Providers.OpenAI.Models.OpenAITranscriptionModelCatalog>();
        return services;
    }

    private static long ReadLong(string? value, long fallback, bool allowZero = false)
        => long.TryParse(value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var parsed)
            && (parsed > 0 || (allowZero && parsed == 0))
                ? parsed
                : fallback;

    private static ModuleParameterDefinition SpeechParameter(string name, string label, string description, string? defaultValue)
        => new(name, label, description, IsRequired: false, IsSecret: false, DefaultValue: defaultValue);

    /// <summary>
    /// Registers the <c>openai-media</c> module (image generation and editing): its descriptor, options read from <c>Modules:openai-media:*</c> and <c>OPENAI_API_KEY</c>, the host policy
    /// (<c>Lari:Providers:OpenAIImage</c>), an HTTP client that has no timeout of its own and never follows redirects (so the key cannot reach another host), the image factory and the model catalog.
    /// </summary>
    /// <param name="services">Service collection to extend.</param>
    /// <returns>The same collection.</returns>
    public static IServiceCollection AddOpenAIMediaGeneration(this IServiceCollection services)
    {
        services.AddSingleton(new ModuleDescriptor("openai-media", ModuleCategory.ModelProvider, "OpenAI Media Generation")
        {
            IsMediaOnly = true,
            Parameters =
            [
                new ModuleParameterDefinition("ApiKey", "API key", "OpenAI API key", IsRequired: true, IsSecret: true),
                new ModuleParameterDefinition("BaseUrl", "Base URL", "OpenAI API base URL, https only", IsRequired: false, IsSecret: false, DefaultValue: OpenAIOptions.DefaultBaseUrl) { Type = ModuleParameterType.Url },
                new ModuleParameterDefinition("AllowedBaseHosts", "Allowed base hosts", "Comma-separated hosts the base URL may use; can only narrow the host operator list (Lari:Providers:OpenAIImage:AllowedBaseHosts)", IsRequired: false, IsSecret: false, DefaultValue: "api.openai.com") { Type = ModuleParameterType.List },
                new ModuleParameterDefinition("ImageModel", "Image model", "OpenAI image model", IsRequired: false, IsSecret: false, DefaultValue: OpenAIOptions.DefaultImageModel) { Type = ModuleParameterType.Enum, AllowedValues = [new(OpenAIOptions.DefaultImageModel), new("gpt-image-2")], AllowCustomValue = true, OptionsSource = ModuleParameterOptionsSources.ModelCatalog, ModelKind = "image" },
                new ModuleParameterDefinition("TimeoutSeconds", "Timeout", "Timeout of one call, in seconds; capped by the host ceiling (Lari:Providers:OpenAIImage:MaxTimeoutSeconds)", IsRequired: false, IsSecret: false, DefaultValue: "180") { Type = ModuleParameterType.Int, Min = 1, Unit = "seconds" }
            ]
        });

        services.AddOptions<OpenAIOptions>().Configure<IConfiguration>((options, configuration) =>
        {
            options.ApiKey = configuration["Modules:openai-media:ApiKey"]
                ?? configuration["OPENAI_API_KEY"]
                ?? options.ApiKey;
            options.BaseUrl = configuration["Modules:openai-media:BaseUrl"] ?? options.BaseUrl;
            options.ImageModel = configuration["Modules:openai-media:ImageModel"] ?? options.ImageModel;
            if (int.TryParse(configuration["Modules:openai-media:TimeoutSeconds"], out var timeout) && timeout > 0)
                options.TimeoutSeconds = timeout;
        });
        services.AddOptions<OpenAIImageHostPolicy>().Configure<IServiceProvider>((policy, serviceProvider) =>
        {
            if (serviceProvider.GetService<IConfiguration>() is not { } configuration)
            {
                return;
            }

            var section = configuration.GetSection(OpenAIImageHostPolicy.ConfigurationSection);
            policy.AllowedBaseHosts = Lari.AI.Core.Providers.Domain.ProviderEndpointPolicy.ReadOperatorHosts(
                section["AllowedBaseHosts"],
                section.GetSection("AllowedBaseHosts").GetChildren().Select(child => child.Value),
                policy.AllowedBaseHosts);
            policy.MaxTimeoutSeconds = (int)ReadLong(section["MaxTimeoutSeconds"], policy.MaxTimeoutSeconds);
        });

        // The client applies its own deadline (TimeoutSeconds, tenant-configurable under a host ceiling). A redirect is
        // never followed, so the API key cannot be sent to another host.
        services.AddHttpClient(ImageHttpClientName, client => client.Timeout = Timeout.InfiniteTimeSpan)
            .AddHttpMessageHandler(() => new Lari.AI.Core.Providers.Domain.TransientHttpRetryHandler())
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });
        services.AddSingleton<IImageGenerationClientFactory, OpenAIImageGenerationClientFactory>();
        services.AddSingleton<Lari.AI.Core.Providers.Ports.IMediaModelCatalog, Lari.AI.Providers.OpenAI.Models.OpenAIMediaModelCatalog>();
        return services;
    }
}
