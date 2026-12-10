using Lari.AI.Core.Shared.Errors;
using Lari.AI.Core.Generation.Download;
using Lari.AI.Core.Providers.Domain;
using Lari.AI.Providers.GoogleGemini.Media;

namespace Lari.AI.Providers.GoogleGemini.Configuration;

/// <summary>
/// Builds the options of one tenant from its module parameters and the host policy. The host policy is where the rules
/// are enforced: the base URL (which receives the API key) must be on the host list, and every tier, size, duration and
/// limit a tenant asks for is lowered to the host ceiling, never raised.
/// </summary>
internal static class GeminiOptionsBuilder
{
    public static GeminiOptions Build(IReadOnlyDictionary<string, string> config, GeminiHostPolicy? hostPolicy = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        var policy = hostPolicy ?? new GeminiHostPolicy();
        var maxImageSize = GeminiTiers.NormalizeImageSize(policy.MaxImageSize) ?? GeminiHostPolicy.DefaultMaxImageSize;
        var maxVideoResolution = GeminiTiers.NormalizeVideoResolution(policy.MaxVideoResolution) ?? GeminiHostPolicy.DefaultMaxVideoResolution;
        var hostCeilingSeconds = Math.Clamp(policy.MaxVideoDurationSeconds, GeminiRules.MinVideoSeconds, GeminiHostPolicy.HardMaxVideoDurationSeconds);
        var timeoutCeiling = Math.Max(1, policy.MaxTimeoutSeconds);

        var options = new GeminiOptions
        {
            ApiKey = ModuleConfigReader.Required(config, "ApiKey"),
            BaseUrl = ModuleConfigReader.Value(config, "BaseUrl", GeminiOptions.DefaultBaseUrl),
            ApiRevision = Token(config, "ApiRevision", GeminiOptions.DefaultApiRevision),
            ChatModel = Model(config, "ModelId", GeminiOptions.DefaultChatModel),
            EmbeddingModel = Model(config, "EmbedModel", GeminiOptions.DefaultEmbeddingModel),
            EmbeddingDimensions = ModuleConfigReader.Positive(config, "EmbedDimensions", 0) is var dimensions and > 0
                ? Math.Clamp(dimensions, 128, 3072)
                : null,
            ChatTimeoutSeconds = Math.Min(ModuleConfigReader.Positive(config, "ChatTimeoutSeconds", GeminiOptions.DefaultChatTimeoutSeconds), timeoutCeiling),
            StreamIdleTimeoutSeconds = Math.Min(ModuleConfigReader.NonNegative(config, "StreamIdleTimeoutSeconds", GeminiOptions.DefaultStreamIdleTimeoutSeconds), 3600),
            ModelCatalogCacheMinutes = Math.Min(ModuleConfigReader.NonNegative(config, "ModelCatalogCacheMinutes", GeminiOptions.DefaultModelCatalogCacheMinutes), 1440),
            ChatThinkingLevel = ChatThinking(ModuleConfigReader.Value(config, "DefaultThinkingLevel", string.Empty)),
            ImageModel = Model(config, "ImageModel", GeminiOptions.DefaultImageModel),
            ImageSize = GeminiTiers.LowerImageSize(
                Tier(GeminiTiers.NormalizeImageSize(ModuleConfigReader.Value(config, "ImageSize", GeminiOptions.DefaultImageSize)), "ImageSize"),
                maxImageSize),
            ThinkingLevel = Thinking(ModuleConfigReader.Value(config, "ThinkingLevel", GeminiOptions.DefaultThinkingLevel)),
            SpeechModel = Model(config, "SpeechModel", GeminiOptions.DefaultSpeechModel),
            SpeechVoice = Voice(config, "DefaultVoiceId", GeminiOptions.DefaultSpeechVoice),
            SpeechTimeoutSeconds = Math.Min(ModuleConfigReader.Positive(config, "SpeechTimeoutSeconds", GeminiOptions.DefaultSpeechTimeoutSeconds), timeoutCeiling),
            VideoModel = Model(config, "VideoModel", GeminiOptions.DefaultVideoModel),
            VideoResolution = GeminiTiers.LowerVideoResolution(
                Tier(GeminiTiers.NormalizeVideoResolution(ModuleConfigReader.Value(config, "VideoResolution", GeminiOptions.DefaultVideoResolution)), "VideoResolution"),
                maxVideoResolution),
            MaxVideoResolution = maxVideoResolution,
            MaxImageSize = maxImageSize,
            // Stored interactions keep prompts and answers at the service for days. Both the host and the tenant must ask for it.
            StoreInteractions = policy.AllowStoreInteractions && ModuleConfigReader.Flag(config, "StoreInteractions", false),
            ImageTimeoutSeconds = Math.Min(ModuleConfigReader.Positive(config, "ImageTimeoutSeconds", GeminiOptions.DefaultImageTimeoutSeconds), timeoutCeiling),
            TimeoutSeconds = Math.Min(ModuleConfigReader.Positive(config, "TimeoutSeconds", GeminiOptions.DefaultVideoTimeoutSeconds), timeoutCeiling),
            PollIntervalSeconds = ModuleConfigReader.NonNegative(config, "PollIntervalSeconds", 5),
            MaxPollAttempts = ModuleConfigReader.Positive(config, "MaxPollAttempts", 120),
            MaxRetries = Math.Min(ModuleConfigReader.NonNegative(config, "MaxRetries", 2), Math.Max(0, policy.MaxRetries)),
            RetryBaseDelaySeconds = Math.Min(ModuleConfigReader.NonNegative(config, "RetryBaseDelaySeconds", 2), 30),
            MaxRetryAfterSeconds = Math.Max(0, policy.MaxRetryAfterSeconds),
            MaxDurationSeconds = Math.Min(ModuleConfigReader.Positive(config, "MaxDurationSeconds", hostCeilingSeconds), hostCeilingSeconds),
            MaxImageCount = Math.Max(1, policy.MaxImageCount),
            MaxResponseBytes = Math.Max(1, policy.MaxResponseBytes),
            MaxRequestBytes = Math.Max(1, policy.MaxRequestBytes),
            MaxInlineVideoBytes = Math.Max(1, policy.MaxInlineVideoBytes),
            AllowedDownloadHosts = SafeMediaHostPolicy.Narrow(
                policy.AllowedDownloadHosts,
                config.TryGetValue("AllowedDownloadHosts", out var hosts) ? SafeMediaHostPolicy.Parse(hosts) : []),
            MaxDownloadBytes = Math.Min(
                ModuleConfigReader.PositiveLong(config, "MaxDownloadBytes", GeminiHostPolicy.DefaultMaxDownloadBytes),
                Math.Max(1, policy.MaxDownloadBytes))
        };
        ApplyImageApi(options, ModuleConfigReader.Value(config, "ImageApi", string.Empty));
        ValidateBaseUrl(options, policy);
        return options;
    }

    /// <summary>
    /// An explicit <c>ImageApi</c> always wins. When it is empty the surface follows the model: <c>gemini-3.1-flash-lite-image</c> answers
    /// "no image" through Interactions and needs <c>generateContent</c>; every other model uses Interactions.
    /// </summary>
    private static void ApplyImageApi(GeminiOptions options, string value)
    {
        switch (value.Trim().ToLowerInvariant())
        {
            case "":
                options.UseModelDefaultImageApi(options.ImageModel);
                break;
            case "interactions":
                options.ImageApi = GeminiImageApi.Interactions;
                break;
            case "generate-content" or "generatecontent":
                options.ImageApi = GeminiImageApi.GenerateContent;
                break;
            default:
                throw Invalid("ImageApi is not supported; use interactions or generate-content.");
        }
    }

    private static string Model(IReadOnlyDictionary<string, string> config, string key, string fallback)
    {
        var value = ModuleConfigReader.Value(config, key, fallback);
        return GeminiRules.IsModelId(value)
            ? value
            : throw Invalid($"{key} must be a model id of letters, digits, dot, underscore and hyphen.");
    }

    private static string Voice(IReadOnlyDictionary<string, string> config, string key, string fallback)
    {
        var value = ModuleConfigReader.Value(config, key, fallback);
        return GeminiRules.IsVoiceId(value)
            ? value
            : throw Invalid($"{key} must be a voice name or id of letters, digits, underscore and hyphen.");
    }

    private static string Token(IReadOnlyDictionary<string, string> config, string key, string fallback)
    {
        var value = ModuleConfigReader.Value(config, key, fallback);
        return value.Length <= 32 && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-')
            ? value
            : throw Invalid($"{key} must be at most 32 letters, digits, dot, underscore or hyphen.");
    }

    private static string Thinking(string value)
    {
        var level = GeminiOptions.ThinkingLevels.FirstOrDefault(known => string.Equals(known, value.Trim(), StringComparison.OrdinalIgnoreCase));
        return level ?? throw Invalid(
            $"ThinkingLevel is not supported; use {string.Join(", ", GeminiOptions.ThinkingLevels)}.");
    }

    private static string? ChatThinking(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var level = new[] { "minimal", "low", "medium", "high" }.FirstOrDefault(known => string.Equals(known, value.Trim(), StringComparison.OrdinalIgnoreCase));
        return level ?? throw Invalid(
            "DefaultThinkingLevel is not supported; use minimal, low, medium or high.");
    }

    private static string Tier(string? canonical, string key)
        => canonical ?? throw Invalid($"{key} is not a supported value.");

    private static LariException Invalid(string message) => new(LariErrorCategory.InvalidRequest, "The Gemini module configuration is invalid: " + message);

    /// <summary>The base URL must be an absolute https URL on an allowed host (exact name or a subdomain); the key is sent there.</summary>
    private static void ValidateBaseUrl(GeminiOptions options, GeminiHostPolicy policy)
        => ProviderEndpointPolicy.Validate(options.BaseUrl, policy.AllowedBaseHosts, "Gemini");
}
