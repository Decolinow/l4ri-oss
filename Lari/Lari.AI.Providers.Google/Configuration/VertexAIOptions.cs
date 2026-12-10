namespace Lari.AI.Providers.Google.Configuration;

/// <summary>Settings of one Vertex AI chat and embedding module (<c>google</c>). For tenant modules they come from the module parameters of the same names.</summary>
public class VertexAIOptions
{
    /// <summary>Google Cloud project id (parameter <c>ProjectId</c>); required.</summary>
    public string ProjectId { get; set; } = string.Empty;
    /// <summary>Vertex AI region (parameter <c>Location</c>). Default <c>us-central1</c>.</summary>
    public string Location { get; set; } = "us-central1";
    /// <summary>Chat default; the same model and price as the Gemini API provider.</summary>
    public const string DefaultModelId = "gemini-3.5-flash-lite";

    /// <summary>
    /// Embedding default: text-embedding-005, the cheapest current Vertex text embedding (listed under "Text embeddings
    /// excluding Gemini Embedding" on cloud.google.com/vertex-ai/generative-ai/pricing, verified 2026-11-25). The Vertex
    /// REST docs limit gemini-embedding-001 to a single input text per request while this client sends batches, so it
    /// is not the default. Google retires
    /// text-embedding-004 and -005 together on 2027-04-01 (docs.cloud.google.com/vertex-ai/generative-ai/docs/learn/model-versions);
    /// -004, the former default, is therefore not offered any more.
    /// </summary>
    public const string DefaultEmbedModel = "text-embedding-005";

    /// <summary>Default chat model id (parameter <c>ModelId</c>), used when a request names none. Default <see cref="DefaultModelId"/>.</summary>
    public string ModelId { get; set; } = DefaultModelId;
    /// <summary>Default embedding model id (parameter <c>EmbedModel</c>). Default <see cref="DefaultEmbedModel"/>.</summary>
    public string EmbedModel { get; set; } = DefaultEmbedModel;
    /// <summary>Endpoint host (or host:port) overriding <c>{Location}-aiplatform.googleapis.com</c> (parameter <c>ApiEndpoint</c>); <see langword="null"/> by default. It must be on the host operator list.</summary>
    public string? ApiEndpoint { get; set; }

    /// <summary>
    /// The provider URI reported in client metadata: <c>https://{ApiEndpoint}</c> when an endpoint is set (it takes priority over the location),
    /// otherwise the regional host <c>https://{Location}-aiplatform.googleapis.com</c>.
    /// </summary>
    internal Uri ResolveProviderUri()
        => new(string.IsNullOrWhiteSpace(ApiEndpoint)
            ? $"https://{Location}-aiplatform.googleapis.com"
            : $"https://{ApiEndpoint.Trim()}");

    /// <summary>Publisher segment of the model path; defaults to "google".</summary>
    public string ModelPublisher { get; set; } = "google";

    /// <summary>When set, this full resource path is used verbatim instead of the constructed path.</summary>
    public string? ModelPath { get; set; }

    /// <summary>Cached content resource name for reduced cost/latency.</summary>
    public string? CachedContent { get; set; }

    /// <summary>Safety settings added to every chat request (parameter <c>SafetySettings</c>, <c>Category=Threshold</c> pairs separated by semicolons). Entries that do not parse into valid enum names are ignored when the request is built. Empty by default.</summary>
    public IReadOnlyList<SafetySettingDescriptor> SafetySettings { get; set; } = [];

    /// <summary>
    /// Thinking of a chat call whose caller sets no reasoning effort: <c>minimal</c>, <c>low</c>, <c>medium</c> or
    /// <c>high</c>; null keeps the model default.
    /// </summary>
    public string? DefaultThinkingLevel { get; set; }
}

/// <summary>A safety setting given by the names of a <c>HarmCategory</c> and a <c>HarmBlockThreshold</c>, as read from configuration.</summary>
public sealed class SafetySettingDescriptor
{
    /// <summary>Name of a <c>HarmCategory</c> enum value (e.g. <c>DangerousContent</c>).</summary>
    public string Category { get; set; } = string.Empty;

    /// <summary>Name of a <c>HarmBlockThreshold</c> enum value (e.g. <c>BlockOnlyHigh</c>).</summary>
    public string Threshold { get; set; } = string.Empty;

    /// <summary>
    /// Parses a compact "Category=Threshold;Category=Threshold" string
    /// (used by flat-config factories and host configuration).
    /// </summary>
    public static IReadOnlyList<SafetySettingDescriptor> ParseList(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return [];
        }

        return raw.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(pair => pair.Split('=', 2))
            .Where(parts => parts.Length == 2)
            .Select(parts => new SafetySettingDescriptor
            {
                Category = parts[0].Trim(),
                Threshold = parts[1].Trim()
            })
            .ToList();
    }
}