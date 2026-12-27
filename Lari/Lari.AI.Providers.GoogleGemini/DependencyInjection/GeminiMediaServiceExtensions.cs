using System.Globalization;
using Lari.AI.Core.Generation.Download;
using Lari.AI.Core.Generation.Ports;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Providers.GoogleGemini.Chat;
using Lari.AI.Providers.GoogleGemini.Configuration;
using Lari.AI.Providers.GoogleGemini.Media;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Dependency-injection registration of the <c>google-gemini-media</c> image, video and speech module.</summary>
public static class GeminiMediaServiceExtensions
{
    /// <summary>Module id: <c>google-gemini-media</c>.</summary>
    public const string ModuleName = GeminiOptions.ModuleName;
    /// <summary>Name of the named HTTP client used by this module: <c>lari-google-gemini-media</c>.</summary>
    public const string HttpClientName = "lari-google-gemini-media";

    /// <summary>
    /// Registers the <c>google-gemini-media</c> module: its descriptor, the host policy and the image, video and speech factories.
    /// The module needs the API key of a paid-plan project (the free tier does not offer these models and uses the data);
    /// the key is a tenant secret and is only ever sent as the <c>x-goog-api-key</c> header to the configured base URL host.
    /// The ceilings and host lists are host policy under <c>Lari:Providers:GoogleGemini</c> (<c>AllowedBaseHosts</c>,
    /// <c>AllowedDownloadHosts</c>, <c>MaxImageSize</c>, <c>MaxVideoResolution</c>, <c>MaxVideoDurationSeconds</c>,
    /// <c>MaxImageCount</c>, <c>MaxResponseBytes</c>, <c>MaxRequestBytes</c>, <c>MaxInlineVideoBytes</c>,
    /// <c>MaxDownloadBytes</c>, <c>MaxTimeoutSeconds</c>, <c>MaxRetries</c>, <c>MaxRetryAfterSeconds</c>,
    /// <c>AllowStoreInteractions</c>, <c>AllowPrivateDestinations</c>); a tenant parameter can only narrow a list or lower
    /// a ceiling.
    /// </summary>
    public static IServiceCollection AddGoogleGeminiMedia(this IServiceCollection services)
    {
        services.AddSingleton(new ModuleDescriptor(ModuleName, ModuleCategory.ModelProvider, "Google Gemini Image, Video and Speech")
        {
            IsMediaOnly = true,
            Parameters =
            [
                new ModuleParameterDefinition("ApiKey", "API key", "Gemini API key of a paid-plan project", IsRequired: true, IsSecret: true),
                Parameter("BaseUrl", "Base URL", "Gemini API base URL, https only, on a host the operator allows", GeminiOptions.DefaultBaseUrl) with { Type = ModuleParameterType.Url },
                Parameter("ApiRevision", "API revision", "Api-Revision header sent with Interactions calls; never implicit", GeminiOptions.DefaultApiRevision) with { Type = ModuleParameterType.Enum, AllowedValues = [new("2026-05-20")], AllowCustomValue = true, ValidationPattern = @"^[A-Za-z0-9._-]{1,32}$", FormatHint = "up to 32 letters, digits, dot, underscore or hyphen" },
                Parameter("ImageApi", "Image API", "interactions or generate-content; empty follows the image model (generate-content for gemini-3.1-flash-lite-image, otherwise interactions)", null) with { Type = ModuleParameterType.Enum, AllowedValues = [new("interactions"), new("generate-content")] },
                Parameter("ImageModel", "Image model", "Image model id", GeminiOptions.DefaultImageModel) with { Type = ModuleParameterType.Enum, AllowedValues = [new("gemini-nano-banana-2.1"), new("gemini-3.1-flash-lite-image")], AllowCustomValue = true, OptionsSource = ModuleParameterOptionsSources.ModelCatalog, ModelKind = "image", ValidationPattern = @"^[A-Za-z0-9][A-Za-z0-9._-]{0,99}$", FormatHint = "a model id" },
                Parameter("ImageSize", "Image size", "1K, 2K or 4K; lowered to the host ceiling", GeminiOptions.DefaultImageSize) with { Type = ModuleParameterType.Enum, AllowedValues = [new("1K"), new("2K"), new("4K")] },
                Parameter("ThinkingLevel", "Thinking level", "default, minimal, low, medium or high; thinking is billed", GeminiOptions.DefaultThinkingLevel) with { Type = ModuleParameterType.Enum, AllowedValues = [new("default"), new("minimal"), new("low"), new("medium"), new("high")] },
                Parameter("SpeechModel", "Speech model", "Text-to-speech model id; empty uses gemini-3.8-flash-tts", null) with { Type = ModuleParameterType.Enum, AllowedValues = [new("gemini-3.8-flash-tts"), new("gemini-3.8-flash-lite-tts")], AllowCustomValue = true, OptionsSource = ModuleParameterOptionsSources.ModelCatalog, ModelKind = "speech", ValidationPattern = @"^[A-Za-z0-9][A-Za-z0-9._-]{0,99}$", FormatHint = "a model id" },
                Parameter("DefaultVoiceId", "Default voice", "Prebuilt voice name (for example Kore) or a voice_... id, used when a speech request names no voice", GeminiOptions.DefaultSpeechVoice) with { ValidationPattern = @"^[A-Za-z0-9][A-Za-z0-9_-]{0,99}$", FormatHint = "a voice name or id" },
                Parameter("SpeechTimeoutSeconds", "Speech timeout", "Deadline of one speech call, retries included, in seconds", "120") with { Type = ModuleParameterType.Int, Min = 1, Unit = "seconds" },
                Parameter("VideoModel", "Video model", "Gemini Omni model id", GeminiOptions.DefaultVideoModel) with { Type = ModuleParameterType.Enum, AllowedValues = [new("gemini-omni-1.2-flash")], AllowCustomValue = true, OptionsSource = ModuleParameterOptionsSources.ModelCatalog, ModelKind = "video", ValidationPattern = @"^[A-Za-z0-9][A-Za-z0-9._-]{0,99}$", FormatHint = "a model id" },
                Parameter("VideoResolution", "Video resolution", "360p, 720p, 1080p or 4K; lowered to the host ceiling", GeminiOptions.DefaultVideoResolution) with { Type = ModuleParameterType.Enum, AllowedValues = [new("360p"), new("720p"), new("1080p"), new("4K")] },
                Parameter("MaxDurationSeconds", "Max duration", "Longest video, in seconds; lowered to the host ceiling", "10") with { Type = ModuleParameterType.Int, Min = 1, Unit = "seconds" },
                Parameter("StoreInteractions", "Store interactions", "Keep interactions at the service (up to 55 days); needs the host to allow it and enables background renders", "false") with { Type = ModuleParameterType.Bool },
                Parameter("AllowedDownloadHosts", "Download hosts", "Comma-separated hosts a video may be downloaded from; can only narrow the host operator list", "generativelanguage.googleapis.com") with { Type = ModuleParameterType.List },
                Parameter("MaxDownloadBytes", "Max download bytes", "Largest video downloaded, in bytes; lowered to the host ceiling", "200000000") with { Type = ModuleParameterType.Int, Min = 1, Unit = "bytes" },
                Parameter("ImageTimeoutSeconds", "Image timeout", "Deadline of one image call, retries included, in seconds", "120") with { Type = ModuleParameterType.Int, Min = 1, Unit = "seconds" },
                Parameter("TimeoutSeconds", "Timeout", "Deadline of one video call, retries included, in seconds", "600") with { Type = ModuleParameterType.Int, Min = 1, Unit = "seconds" },
                Parameter("PollIntervalSeconds", "Poll interval", "Seconds between status checks of a background render", "5") with { Type = ModuleParameterType.Int, Min = 1, Unit = "seconds" },
                Parameter("MaxPollAttempts", "Poll attempts", "Status checks before a background render gives up waiting", "120") with { Type = ModuleParameterType.Int, Min = 1 },
                Parameter("MaxRetries", "Max retries", "Retries after a rate limit or a server error", "2") with { Type = ModuleParameterType.Int, Min = 0 },
                Parameter("RetryBaseDelaySeconds", "Retry delay", "Base delay between retries, in seconds", "2") with { Type = ModuleParameterType.Int, Min = 1, Unit = "seconds" }
            ]
        });
        RegisterHostPolicy(services);

        // The client applies its own deadlines (tenant-configurable under a host ceiling). A redirect is never followed, so
        // the key cannot travel to another host, and every connection refuses a private, loopback, link-local or metadata
        // destination unless the operator turned the guard off for a private egress proxy.
        services.AddHttpClient(HttpClientName, client => client.Timeout = Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(provider => SafeMediaHttpHandler.Create(
                provider.GetService<IOptions<GeminiHostPolicy>>()?.Value.AllowPrivateDestinations == true));
        services.AddSingleton<IImageGenerationClientFactory, GeminiImageClientFactory>();
        services.AddSingleton<IVideoGenerationClientFactory, GeminiVideoClientFactory>();
        services.AddSingleton<ISpeechSynthesisClientFactory, GeminiSpeechClientFactory>();
        services.TryAddSingleton(_ => new GeminiModelCatalogCache());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<Lari.AI.Core.Providers.Ports.IMediaModelCatalog, GeminiMediaModelCatalog>());
        return services;
    }

    /// <summary>Binds the host policy (<c>Lari:Providers:GoogleGemini</c>) shared by the media and the chat module. Safe to call twice.</summary>
    internal static void RegisterHostPolicy(IServiceCollection services)
        => services.AddOptions<GeminiHostPolicy>().Configure<IServiceProvider>((policy, serviceProvider) =>
        {
            if (serviceProvider.GetService<IConfiguration>() is not { } configuration)
            {
                return;
            }

            Apply(policy, configuration.GetSection(GeminiHostPolicy.ConfigurationSection));
        });

    internal static void Apply(GeminiHostPolicy policy, IConfiguration section)
    {
        var baseHosts = SafeMediaHostPolicy.Parse(section["AllowedBaseHosts"], Children(section, "AllowedBaseHosts"));
        if (baseHosts.Count > 0)
        {
            policy.AllowedBaseHosts = baseHosts;
        }

        var downloadHosts = SafeMediaHostPolicy.Parse(section["AllowedDownloadHosts"], Children(section, "AllowedDownloadHosts"));
        if (downloadHosts.Count > 0)
        {
            policy.AllowedDownloadHosts = downloadHosts;
        }

        if (GeminiTiers.NormalizeImageSize(section["MaxImageSize"]) is { } imageSize)
        {
            policy.MaxImageSize = imageSize;
        }

        if (GeminiTiers.NormalizeVideoResolution(section["MaxVideoResolution"]) is { } resolution)
        {
            policy.MaxVideoResolution = resolution;
        }

        policy.MaxVideoDurationSeconds = (int)ReadLong(section["MaxVideoDurationSeconds"], policy.MaxVideoDurationSeconds);
        policy.MaxImageCount = (int)ReadLong(section["MaxImageCount"], policy.MaxImageCount);
        policy.MaxResponseBytes = ReadLong(section["MaxResponseBytes"], policy.MaxResponseBytes);
        policy.MaxRequestBytes = ReadLong(section["MaxRequestBytes"], policy.MaxRequestBytes);
        policy.MaxInlineVideoBytes = ReadLong(section["MaxInlineVideoBytes"], policy.MaxInlineVideoBytes);
        policy.MaxDownloadBytes = ReadLong(section["MaxDownloadBytes"], policy.MaxDownloadBytes);
        policy.MaxTimeoutSeconds = (int)ReadLong(section["MaxTimeoutSeconds"], policy.MaxTimeoutSeconds);
        policy.MaxRetries = (int)ReadLong(section["MaxRetries"], policy.MaxRetries, allowZero: true);
        policy.MaxRetryAfterSeconds = (int)ReadLong(section["MaxRetryAfterSeconds"], policy.MaxRetryAfterSeconds, allowZero: true);
        policy.AllowStoreInteractions = bool.TryParse(section["AllowStoreInteractions"], out var store) && store;
        policy.AllowPrivateDestinations = bool.TryParse(section["AllowPrivateDestinations"], out var allow) && allow;
    }

    private static IEnumerable<string?> Children(IConfiguration section, string key)
        => section.GetSection(key).GetChildren().Select(child => child.Value);

    private static long ReadLong(string? value, long fallback, bool allowZero = false)
        => long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed)
            && (parsed > 0 || (allowZero && parsed == 0))
                ? parsed
                : fallback;

    private static ModuleParameterDefinition Parameter(string name, string label, string description, string? defaultValue)
        => new(name, label, description, IsRequired: false, IsSecret: false, DefaultValue: defaultValue);
}
