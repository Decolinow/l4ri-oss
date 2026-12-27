namespace Lari.AI.Core.Retrieval.Domain;

/// <summary>Names of the metadata keys stored with indexed chunks.</summary>
public static class RagMetadataKeys
{
    /// <summary>The chunk text.</summary>
    public const string Content = "content";
    /// <summary>The block types the chunk contains.</summary>
    public const string BlockTypes = "blockTypes";
    /// <summary>Identifier of the document.</summary>
    public const string DocumentId = "documentId";
    /// <summary>Heading path of the chunk's section.</summary>
    public const string SectionPath = "sectionPath";
    /// <summary>Identifier of the collection.</summary>
    public const string CollectionId = "collectionId";
    /// <summary>Title of the document.</summary>
    public const string Title = "title";
    /// <summary>Description of the document.</summary>
    public const string Description = "description";
    /// <summary>Tags of the document.</summary>
    public const string Tags = "tags";
    /// <summary>Importance of the document.</summary>
    public const string Importance = "importance";
    /// <summary>Original file name.</summary>
    public const string FileName = "fileName";
    /// <summary>Position of the chunk in the document.</summary>
    public const string ChunkIndex = "chunkIndex";

    /// <summary>First source page of a chunk (1-based; absent for formats without pages).</summary>
    public const string PageStart = "pageStart";

    /// <summary>Last source page of a chunk; equal to <see cref="PageStart"/> for a chunk inside one page.</summary>
    public const string PageEnd = "pageEnd";

    /// <summary>First character of the chunk's own text in the stored document content (inclusive).</summary>
    public const string CharStart = "charStart";

    /// <summary>End of the chunk's own text in the stored document content (exclusive).</summary>
    public const string CharEnd = "charEnd";

    /// <summary>Metadata key of the model id that embedded the chunk; absent when the embedder reports none.</summary>
    public const string EmbeddingModel = "embeddingModel";
}
