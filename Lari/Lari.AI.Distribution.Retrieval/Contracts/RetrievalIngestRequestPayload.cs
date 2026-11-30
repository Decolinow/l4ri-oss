using Lari.AI.Core.Retrieval.Domain;

namespace Lari.AI.Distribution.Retrieval.Contracts;

/// <summary>Wire payload of the <c>ingest</c> operation of the <c>retrieval</c> capability.</summary>
/// <param name="SchemaVersion">The version of the payload format (currently 1).</param>
/// <param name="CollectionName">The collection the documents go into.</param>
/// <param name="Documents">The documents to index.</param>
public sealed record RetrievalIngestRequestPayload(
    int SchemaVersion,
    string CollectionName,
    IReadOnlyList<RagDocument> Documents);

/// <summary>Wire payload of the response to the <c>ingest</c> operation.</summary>
/// <param name="SchemaVersion">The version of the payload format (currently 1).</param>
public sealed record RetrievalIngestResponsePayload(int SchemaVersion);
