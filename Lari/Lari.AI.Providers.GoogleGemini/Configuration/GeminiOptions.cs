namespace Lari.AI.Providers.GoogleGemini.Configuration;

/// <summary>Which Gemini API surface carries the image calls.</summary>
public enum GeminiImageApi
{
    /// <summary><c>POST /v1beta/interactions</c> with the pinned <c>Api-Revision</c>.</summary>
    Interactions,

    /// <summary><c>POST /v1beta/models/{model}:generateContent</c>.</summary>
    GenerateContent
}

/// <summary>Settings of the <c>google-gemini-media</c> module for one tenant, after the host ceilings were applied.</summary>
public sealed class GeminiOptions
{
    /// <summary>Module id of the media module: <c>google-gemini-media</c>.</summary>
    public const string ModuleName = "google-gemini-media";

    /// <summary>The chat and embedding module (<c>google-gemini</c>); it is also the chat client name and the pricing catalog provider.</summary>
    public const string ChatModuleName = "google-gemini";

    /// <summary>
    /// Default chat model: a stable (not preview) Flash-Lite model that Google's model page recommends for new projects
    /// and that is generally available on the paid tier (read 2026-11-25).
    /// </summary>
    public const string DefaultChatModel = "gemini-3.5-flash-lite";

    /// <summary>Default embedding model: <c>gemini-embedding-2</c>.</summary>
    public const string DefaultEmbeddingModel = "gemini-embedding-2";
    /// <summary>Default <see cref="ChatTimeoutSeconds"/>: 300 seconds.</summary>
    public const int DefaultChatTimeoutSeconds = 300;
    /// <summary>Default <see cref="StreamIdleTimeoutSeconds"/>: 120 seconds.</summary>
    public const int DefaultStreamIdleTimeoutSeconds = 120;
    /// <summary>Default <see cref="ModelCatalogCacheMinutes"/>: 10 minutes.</summary>
    public const int DefaultModelCatalogCacheMinutes = 10;

    /// <summary>The provider name reported in results and handles.</summary>
    public const string ProviderName = "google-gemini";

    /// <summary>Default API base URL: <c>https://generativelanguage.googleapis.com</c>.</summary>
    public const string DefaultBaseUrl = "https://generativelanguage.googleapis.com";

    /// <summary>The <c>Api-Revision</c> sent with Interactions calls. It is pinned on purpose and never implicit.</summary>
    public const string DefaultApiRevision = "2026-05-20";

    /// <summary>Default image model: <c>gemini-nano-banana-2.1</c>.</summary>
    public const string DefaultImageModel = "gemini-nano-banana-2.1";

    /// <summary>The image model that returns no image through Interactions and is served by <c>generateContent</c>; the default surface for it.</summary>
    public const string GenerateContentOnlyImageModel = "gemini-3.1-flash-lite-image";
    /// <summary>Default video model: <c>gemini-omni-1.2-flash</c>.</summary>
    public const string DefaultVideoModel = "gemini-omni-1.2-flash";
    /// <summary>Default speech model: <c>gemini-3.8-flash-tts</c> (Interactions API text to speech).</summary>
    public const string DefaultSpeechModel = "gemini-3.8-flash-tts";
    /// <summary>Default prebuilt speech voice: <c>Kore</c> (the voice the speech guide uses in its examples).</summary>
    public const string DefaultSpeechVoice = "Kore";
    /// <summary>Default speech <see cref="SpeechTimeoutSeconds"/>: 120 seconds.</summary>
    public const int DefaultSpeechTimeoutSeconds = 120;
    /// <summary>Default <see cref="ImageSize"/>: <c>1K</c>.</summary>
    public const string DefaultImageSize = "1K";
    /// <summary>Default <see cref="ThinkingLevel"/> of image calls: <c>minimal</c>.</summary>
    public const string DefaultThinkingLevel = "minimal";
    /// <summary>Default <see cref="VideoResolution"/>: <c>720p</c>.</summary>
    public const string DefaultVideoResolution = "720p";
    /// <summary>Default <see cref="ImageTimeoutSeconds"/>: 120 seconds.</summary>
    public const int DefaultImageTimeoutSeconds = 120;
    /// <summary>Default video <see cref="TimeoutSeconds"/>: 600 seconds.</summary>
    public const int DefaultVideoTimeoutSeconds = 600;

    /// <summary>Default base-host list: only <c>generativelanguage.googleapis.com</c>.</summary>
    public static readonly IReadOnlyList<string> DefaultAllowedBaseHosts = ["generativelanguage.googleapis.com"];
    /// <summary>Default download-host list: only <c>generativelanguage.googleapis.com</c>.</summary>
    public static readonly IReadOnlyList<string> DefaultAllowedDownloadHosts = ["generativelanguage.googleapis.com"];

    /// <summary>Thinking levels the module sends; <c>default</c> sends none and leaves the model default.</summary>
    public static readonly IReadOnlyList<string> ThinkingLevels = ["default", "minimal", "low", "medium", "high"];

    /// <summary>The key of a paid-plan project. It is sent only as <c>x-goog-api-key</c> and never appears in a message.</summary>
    public string ApiKey { get; set; } = string.Empty;

    /// <summary>API base URL (module parameter <c>BaseUrl</c>, default <see cref="DefaultBaseUrl"/>). Must be https on a host of <see cref="GeminiHostPolicy.AllowedBaseHosts"/>, because the API key is sent there.</summary>
    public string BaseUrl { get; set; } = DefaultBaseUrl;
    /// <summary>Value of the <c>Api-Revision</c> header sent with Interactions calls (parameter <c>ApiRevision</c>, at most 32 letters, digits, dot, underscore or hyphen). Default <see cref="DefaultApiRevision"/>.</summary>
    public string ApiRevision { get; set; } = DefaultApiRevision;
    /// <summary>API used for image calls (parameter <c>ImageApi</c>: <c>interactions</c> or <c>generate-content</c>). Default: <see cref="GeminiImageApi.GenerateContent"/> for <see cref="GenerateContentOnlyImageModel"/>, otherwise <see cref="GeminiImageApi.Interactions"/>.</summary>
    public GeminiImageApi ImageApi
    {
        get => _imageApi;
        set
        {
            _imageApi = value;
            ImageApiExplicit = true;
        }
    }

    private GeminiImageApi _imageApi = GeminiImageApi.Interactions;

    /// <summary>True when <see cref="ImageApi"/> was set on purpose (parameter <c>ImageApi</c> not empty). An explicit surface is kept for every model, including a model chosen per request.</summary>
    public bool ImageApiExplicit { get; private set; }

    /// <summary>Lets the surface follow the image model (the parameter <c>ImageApi</c> is empty); a later model override may then switch it.</summary>
    internal void UseModelDefaultImageApi(string imageModel)
    {
        _imageApi = DefaultImageApiFor(imageModel);
        ImageApiExplicit = false;
    }

    internal static GeminiImageApi DefaultImageApiFor(string imageModel)
        => string.Equals(imageModel, GenerateContentOnlyImageModel, StringComparison.OrdinalIgnoreCase)
            ? GeminiImageApi.GenerateContent
            : GeminiImageApi.Interactions;
    /// <summary>Default chat model (parameter <c>ModelId</c>; letters, digits, dot, underscore and hyphen). Default <see cref="DefaultChatModel"/>.</summary>
    public string ChatModel { get; set; } = DefaultChatModel;
    /// <summary>Default embedding model (parameter <c>EmbedModel</c>; letters, digits, dot, underscore and hyphen). Default <see cref="DefaultEmbeddingModel"/>.</summary>
    public string EmbeddingModel { get; set; } = DefaultEmbeddingModel;

    /// <summary>Output dimensionality of embeddings; null keeps the model default (3072).</summary>
    public int? EmbeddingDimensions { get; set; }

    /// <summary>Deadline of one chat call, retries and the whole stream included.</summary>
    public int ChatTimeoutSeconds { get; set; } = DefaultChatTimeoutSeconds;

    /// <summary>Seconds without a received line after which a stream is abandoned (0 disables).</summary>
    public int StreamIdleTimeoutSeconds { get; set; } = DefaultStreamIdleTimeoutSeconds;

    /// <summary>Minutes the model list is cached per credential (0 disables the cache).</summary>
    public int ModelCatalogCacheMinutes { get; set; } = DefaultModelCatalogCacheMinutes;

    /// <summary>
    /// Thinking of a chat call whose caller sets no reasoning effort: <c>minimal</c>, <c>low</c>, <c>medium</c> or
    /// <c>high</c>; null keeps the model default.
    /// </summary>
    public string? ChatThinkingLevel { get; set; }

    /// <summary>Image model (parameter <c>ImageModel</c>; letters, digits, dot, underscore and hyphen). Default <see cref="DefaultImageModel"/>.</summary>
    public string ImageModel { get; set; } = DefaultImageModel;
    /// <summary>Image size tier (parameter <c>ImageSize</c>: <c>1K</c>, <c>2K</c> or <c>4K</c>), already lowered to <see cref="MaxImageSize"/>. Default <see cref="DefaultImageSize"/>.</summary>
    public string ImageSize { get; set; } = DefaultImageSize;
    /// <summary>Thinking level of image calls (parameter <c>ThinkingLevel</c>, one of <see cref="ThinkingLevels"/>; thinking is billed). Default <see cref="DefaultThinkingLevel"/>.</summary>
    public string ThinkingLevel { get; set; } = DefaultThinkingLevel;
    /// <summary>Speech model (parameter <c>SpeechModel</c>; letters, digits, dot, underscore and hyphen). Default <see cref="DefaultSpeechModel"/>.</summary>
    public string SpeechModel { get; set; } = DefaultSpeechModel;
    /// <summary>Default speech voice (parameter <c>DefaultVoiceId</c>): a prebuilt voice name such as <c>Kore</c> or a <c>voice_...</c> id. Default <see cref="DefaultSpeechVoice"/>.</summary>
    public string SpeechVoice { get; set; } = DefaultSpeechVoice;
    /// <summary>Deadline in seconds of one speech call, retries included (parameter <c>SpeechTimeoutSeconds</c>). Default 120; positive and at most the host <see cref="GeminiHostPolicy.MaxTimeoutSeconds"/>.</summary>
    public int SpeechTimeoutSeconds { get; set; } = DefaultSpeechTimeoutSeconds;
    /// <summary>Video model (parameter <c>VideoModel</c>; letters, digits, dot, underscore and hyphen). Default <see cref="DefaultVideoModel"/>.</summary>
    public string VideoModel { get; set; } = DefaultVideoModel;
    /// <summary>Video resolution (parameter <c>VideoResolution</c>: <c>360p</c>, <c>720p</c>, <c>1080p</c> or <c>4K</c>), already lowered to <see cref="MaxVideoResolution"/>. Default <see cref="DefaultVideoResolution"/>.</summary>
    public string VideoResolution { get; set; } = DefaultVideoResolution;

    /// <summary>The host ceiling of <see cref="VideoResolution"/>; set by the factory from host policy.</summary>
    public string MaxVideoResolution { get; set; } = GeminiHostPolicy.DefaultMaxVideoResolution;

    /// <summary>Keeps interactions at the service. False by default; true needs the host to allow it and enables background renders.</summary>
    public bool StoreInteractions { get; set; }

    /// <summary>Deadline in seconds of one image call, retries included (parameter <c>ImageTimeoutSeconds</c>). Default 120; positive and at most the host <see cref="GeminiHostPolicy.MaxTimeoutSeconds"/>.</summary>
    public int ImageTimeoutSeconds { get; set; } = DefaultImageTimeoutSeconds;
    /// <summary>Deadline in seconds of one video call, retries included (parameter <c>TimeoutSeconds</c>); also bounds status and cancel calls. Default 600; positive and at most the host <see cref="GeminiHostPolicy.MaxTimeoutSeconds"/>.</summary>
    public int TimeoutSeconds { get; set; } = DefaultVideoTimeoutSeconds;
    /// <summary>Seconds between status checks while waiting for a background video render (parameter <c>PollIntervalSeconds</c>). Default 5; zero or more.</summary>
    public int PollIntervalSeconds { get; set; } = 5;
    /// <summary>Maximum number of status checks while waiting for a background render (parameter <c>MaxPollAttempts</c>). Default 120; positive.</summary>
    public int MaxPollAttempts { get; set; } = 120;
    /// <summary>Maximum retries of a 429 or 5xx answer (parameter <c>MaxRetries</c>). Default 2; between 0 and the host <see cref="GeminiHostPolicy.MaxRetries"/>.</summary>
    public int MaxRetries { get; set; } = 2;
    /// <summary>Base delay in seconds of the exponential retry backoff, used when the answer carries no <c>Retry-After</c> (parameter <c>RetryBaseDelaySeconds</c>). Default 2; between 0 and 30.</summary>
    public int RetryBaseDelaySeconds { get; set; } = 2;
    /// <summary>Longest <c>Retry-After</c> wait that is slept, in seconds; a longer wait fails the call instead. Taken from the host <see cref="GeminiHostPolicy.MaxRetryAfterSeconds"/>; not a tenant parameter.</summary>
    public int MaxRetryAfterSeconds { get; set; } = GeminiHostPolicy.DefaultMaxRetryAfterSeconds;
    /// <summary>Longest video in seconds (parameter <c>MaxDurationSeconds</c>). Defaults to and is at most the host ceiling <see cref="GeminiHostPolicy.MaxVideoDurationSeconds"/> (itself capped at <see cref="GeminiHostPolicy.HardMaxVideoDurationSeconds"/>).</summary>
    public int MaxDurationSeconds { get; set; } = GeminiHostPolicy.DefaultMaxVideoDurationSeconds;
    /// <summary>Largest number of images of one request, one service call each. Taken from the host <see cref="GeminiHostPolicy.MaxImageCount"/> (at least 1); not a tenant parameter.</summary>
    public int MaxImageCount { get; set; } = GeminiHostPolicy.DefaultMaxImageCount;
    /// <summary>Host ceiling of the image size tier, normalized from <see cref="GeminiHostPolicy.MaxImageSize"/>; not a tenant parameter.</summary>
    public string MaxImageSize { get; set; } = GeminiHostPolicy.DefaultMaxImageSize;
    /// <summary>Largest response body read, in bytes. Taken from the host <see cref="GeminiHostPolicy.MaxResponseBytes"/> (at least 1); not a tenant parameter.</summary>
    public long MaxResponseBytes { get; set; } = GeminiHostPolicy.DefaultMaxResponseBytes;
    /// <summary>Largest request body, reference images included, in bytes. Taken from the host <see cref="GeminiHostPolicy.MaxRequestBytes"/> (at least 1); not a tenant parameter.</summary>
    public long MaxRequestBytes { get; set; } = GeminiHostPolicy.DefaultMaxRequestBytes;
    /// <summary>Largest video accepted as inline base64 instead of a downloaded file, in bytes. Taken from the host <see cref="GeminiHostPolicy.MaxInlineVideoBytes"/> (at least 1); not a tenant parameter.</summary>
    public long MaxInlineVideoBytes { get; set; } = GeminiHostPolicy.DefaultMaxInlineVideoBytes;
    /// <summary>Hosts a generated video may be downloaded from (parameter <c>AllowedDownloadHosts</c>, comma separated): the tenant list narrowed by the host <see cref="GeminiHostPolicy.AllowedDownloadHosts"/>.</summary>
    public IReadOnlyList<string> AllowedDownloadHosts { get; set; } = DefaultAllowedDownloadHosts;
    /// <summary>Largest video download in bytes (parameter <c>MaxDownloadBytes</c>). Default <see cref="GeminiHostPolicy.DefaultMaxDownloadBytes"/>; positive and at most the host <see cref="GeminiHostPolicy.MaxDownloadBytes"/>.</summary>
    public long MaxDownloadBytes { get; set; } = GeminiHostPolicy.DefaultMaxDownloadBytes;

    /// <summary>
    /// A copy that runs one image request with another model. An explicit <see cref="ImageApi"/> is kept for
    /// the model; without one the surface follows the model (<see cref="GenerateContentOnlyImageModel"/> needs generateContent, every other model uses Interactions); every host
    /// ceiling and every other setting of this instance is kept.
    /// </summary>
    internal GeminiOptions ForImageModel(string imageModel)
    {
        var copy = (GeminiOptions)MemberwiseClone();
        copy.ImageModel = imageModel;
        if (!ImageApiExplicit)
        {
            copy.UseModelDefaultImageApi(imageModel);
        }

        return copy;
    }
}
