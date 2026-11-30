namespace Lari.AI.Core.Retrieval.Domain;

/// <summary>
/// How many documents of the whole installation (every tenant) are in a status, split by whether the entity extraction left the
/// graph incomplete. Feeds the <c>rag.documents</c> gauge; carries no tenant, collection or document.
/// </summary>
/// <param name="Status">The catalog status.</param>
/// <param name="GraphIncomplete">The document carries the <c>graph_incomplete</c> warning.</param>
/// <param name="Count">Documents in that status with that warning state.</param>
public sealed record RagDocumentCount(RagDocumentStatus Status, bool GraphIncomplete, long Count);
