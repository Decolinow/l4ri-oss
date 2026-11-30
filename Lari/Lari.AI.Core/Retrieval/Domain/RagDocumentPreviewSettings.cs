namespace Lari.AI.Core.Retrieval.Domain;

/// <summary>Limits of the document preview.</summary>
public sealed record RagDocumentPreviewSettings
{
    /// <summary>Whether previews are available. Default <c>true</c>.</summary>
    public bool Enabled { get; init; } = true;
    /// <summary>Minutes a preview is kept. Default 15.</summary>
    public int TtlMinutes { get; init; } = 15;
    /// <summary>Most chunks shown in a preview. Default 20.</summary>
    public int MaxPreviewChunks { get; init; } = 20;
    /// <summary>Most characters shown per chunk. Default 4000.</summary>
    public int MaxChunkCharacters { get; init; } = 4000;
    /// <summary>Largest preview response, in bytes. Default 1 MiB (1,048,576).</summary>
    public int MaxResponseBytes { get; init; } = 1_048_576;

    /// <summary>The default settings.</summary>
    public static RagDocumentPreviewSettings CreateDefault() => new();
}

/// <summary>Limits of the metadata suggestions made for a previewed file.</summary>
public sealed record RagMetadataSuggestionSettings
{
    /// <summary>Whether suggestions are made. Default <c>true</c>.</summary>
    public bool Enabled { get; init; } = true;
    /// <summary>Most keywords suggested. Default 12.</summary>
    public int MaxKeywords { get; init; } = 12;
    /// <summary>Longest suggested description, in characters. Default 500.</summary>
    public int MaxDescriptionCharacters { get; init; } = 500;
    /// <summary>Whether a chat model may write the description. Default <c>true</c>.</summary>
    public bool LlmDescriptionEnabled { get; init; } = true;
    /// <summary>Seconds to wait for the chat model. Default 20.</summary>
    public int LlmTimeoutSeconds { get; init; } = 20;
    /// <summary>Most input tokens sent to the chat model. Default 6000.</summary>
    public int MaxInputTokens { get; init; } = 6000;

    /// <summary>The default settings.</summary>
    public static RagMetadataSuggestionSettings CreateDefault() => new();
}
