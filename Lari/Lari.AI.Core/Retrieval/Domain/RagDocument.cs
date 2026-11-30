namespace Lari.AI.Core.Retrieval.Domain;

/// <summary>
/// A document handed to <see cref="Ports.IRagService"/> for ingestion.
/// </summary>
/// <param name="Id">Document identifier.</param>
/// <param name="Content">Document text.</param>
/// <param name="Metadata">Metadata stored with the chunks; <c>null</c> for none.</param>
public record RagDocument(
    string Id,
    string Content,
    IDictionary<string, object>? Metadata = null);
