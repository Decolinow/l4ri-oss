namespace Lari.AI.Core.Retrieval.Domain;

/// <summary>Ingestion status of a document.</summary>
public enum RagDocumentStatus
{
    /// <summary>The document is being chunked, embedded and indexed.</summary>
    Processing,
    /// <summary>The document is indexed and searchable.</summary>
    Ready,
    /// <summary>Ingestion failed; see the document's error.</summary>
    Failed,
    /// <summary>The document is being removed.</summary>
    Deleting
}
