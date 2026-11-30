namespace Lari.AI.Core.Retrieval.Domain;

/// <summary>
/// Thrown by <c>IRagManagementService.RebuildGraphAsync</c> when the knowledge graph of a document cannot be rebuilt now: the
/// document is not <see cref="RagDocumentStatus.Ready"/>, the tenant has no graph store or no entity extractor, or a rebuild of
/// the document is already running. The administrator API answers it with 409 and <see cref="Code"/>.
/// </summary>
public sealed class RagGraphRebuildNotPossibleException(string code, string message) : InvalidOperationException(message)
{
    /// <summary>The document is not ready.</summary>
    public const string NotReady = "rag_document_not_ready";
    /// <summary>The tenant has no graph store.</summary>
    public const string NoGraphStore = "rag_graph_store_unavailable";
    /// <summary>A rebuild of the document is already running.</summary>
    public const string AlreadyRunning = "rag_graph_rebuild_running";

    /// <summary>A stable code of the refusal: <see cref="NotReady"/>, <see cref="NoGraphStore"/> or <see cref="AlreadyRunning"/>.</summary>
    public string Code { get; } = code;
}
