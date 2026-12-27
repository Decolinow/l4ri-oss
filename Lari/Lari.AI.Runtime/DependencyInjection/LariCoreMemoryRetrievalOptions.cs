using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Runtime.Retrieval.Application;
using Lari.AI.Runtime.Retrieval.EntityExtraction;
using Microsoft.Extensions.Configuration;

namespace Lari.AI.Runtime.DependencyInjection;

/// <summary>Shared host configuration for the Runtime memory and retrieval composition.</summary>
public sealed record LariCoreMemoryRetrievalOptions
{
    /// <summary>
    /// Whether entities are extracted from document chunks (<c>Rag:EntityExtraction:Enabled</c>). Default <c>false</c>.
    /// </summary>
    public bool EnableEntityExtraction { get; init; }

    /// <summary>
    /// Entity extraction thresholds (<c>Rag:EntityExtraction:BatchSize</c>, <c>MaxEntitiesPerChunk</c>, <c>MinChunkCharacters</c>,
    /// <c>MinMentions</c>); they only matter when <see cref="EnableEntityExtraction"/> is on.
    /// </summary>
    public EntityExtractionOptions EntityExtraction { get; init; } = new();

    /// <summary>
    /// Host switch for HyDE query expansion (<c>Rag:HyDE:Enabled</c>), off by default. A collection's <c>HyDEEnabled</c> flag only
    /// has an effect when this is on, because each expansion is a paid chat-model call.
    /// </summary>
    public bool EnableHyDE { get; init; }

    /// <summary>
    /// Host opt-in (<c>Rag:Keyword:AllowProcessLocalIndex</c>) for single-process hosts to use keyword search on the process-local
    /// in-memory index. Off by default: that index is lost on restart and not shared between replicas, so collections that
    /// enable keyword search are refused unless a durable keyword backend is registered.
    /// </summary>
    public bool AllowProcessLocalKeywordIndex { get; init; }
    /// <summary>
    /// Module whose embedding generator serves a collection or memory that pins none (<c>Rag:DefaultEmbeddingModule</c>, for example
    /// <c>openrouter</c> or <c>google-gemini</c>). Empty keeps the host-default generator. The module must be enabled for the tenant.
    /// </summary>
    public string? DefaultEmbeddingModule { get; init; }
    /// <summary>
    /// How long the embedding of a search query is reused for the same tenant, module and model
    /// (<c>Rag:QueryEmbeddingCacheSeconds</c>). Default 5 minutes; zero turns the cache off.
    /// </summary>
    public TimeSpan QueryEmbeddingCacheLifetime { get; init; } = TimeSpan.FromMinutes(5);
    /// <summary>
    /// Dimensions of the document embedding vectors (<c>Rag:EmbeddingDimensions</c>). Default 1536.
    /// </summary>
    public int EmbeddingDimensions { get; init; } = 1536;
    /// <summary>
    /// Dimensions of the memory embedding vectors (<c>Memory:EmbeddingDimensions</c>); defaults to <see cref="EmbeddingDimensions"/>.
    /// </summary>
    public int MemoryEmbeddingDimensions { get; init; } = 1536;
    /// <summary>
    /// Default largest chunk size, in tokens, when documents are split (<c>Rag:MaxTokensPerChunk</c>). Default 500.
    /// </summary>
    public int MaxTokensPerChunk { get; init; } = 500;
    /// <summary>Settings of the document preview (<c>Rag:DocumentPreview</c>).</summary>
    public RagDocumentPreviewSettings PreviewSettings { get; init; } = RagDocumentPreviewSettings.CreateDefault();
    /// <summary>Settings of the metadata suggestions (<c>Rag:MetadataSuggestions</c>).</summary>
    public RagMetadataSuggestionSettings SuggestionSettings { get; init; } = RagMetadataSuggestionSettings.CreateDefault();
    /// <summary>
    /// Longest time the model may take to write a metadata suggestion (<c>Rag:MetadataSuggestions:LlmTimeoutSeconds</c>). Default 20 seconds.
    /// </summary>
    public TimeSpan LlmDescriptionTimeout { get; init; } = TimeSpan.FromSeconds(20);

    /// <summary>Ingestion recovery settings (<c>Rag:Ingestion:*</c>): lease, poll interval, attempts and back-off.</summary>
    public RagIngestionOptions Ingestion { get; init; } = new();

    /// <summary>Binds the existing Rag/Memory configuration keys and fallback rules.</summary>
    public static LariCoreMemoryRetrievalOptions FromConfiguration(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        var embeddingDimensions = configuration.GetValue("Rag:EmbeddingDimensions", 1536);
        return new LariCoreMemoryRetrievalOptions
        {
            EnableEntityExtraction = configuration.GetValue("Rag:EntityExtraction:Enabled", false),
            EntityExtraction = EntityExtractionOptions.FromConfiguration(configuration),
            EnableHyDE = configuration.GetValue("Rag:HyDE:Enabled", false),
            AllowProcessLocalKeywordIndex = configuration.GetValue("Rag:Keyword:AllowProcessLocalIndex", false),
            DefaultEmbeddingModule = configuration["Rag:DefaultEmbeddingModule"],
            QueryEmbeddingCacheLifetime = TimeSpan.FromSeconds(configuration.GetValue("Rag:QueryEmbeddingCacheSeconds", 300)),
            EmbeddingDimensions = embeddingDimensions,
            MemoryEmbeddingDimensions = configuration.GetValue(
                "Memory:EmbeddingDimensions",
                embeddingDimensions),
            MaxTokensPerChunk = configuration.GetValue("Rag:MaxTokensPerChunk", 500),
            PreviewSettings = configuration.GetSection("Rag:DocumentPreview")
                .Get<RagDocumentPreviewSettings>() ?? RagDocumentPreviewSettings.CreateDefault(),
            SuggestionSettings = configuration.GetSection("Rag:MetadataSuggestions")
                .Get<RagMetadataSuggestionSettings>() ?? RagMetadataSuggestionSettings.CreateDefault(),
            LlmDescriptionTimeout = TimeSpan.FromSeconds(
                configuration.GetValue("Rag:MetadataSuggestions:LlmTimeoutSeconds", 20)),
            Ingestion = RagIngestionOptions.FromConfiguration(configuration)
        };
    }
}
