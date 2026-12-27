using Lari.AI.Core.Retrieval.Domain;

namespace Lari.AI.Distribution.Retrieval.Contracts;

/// <summary>Wire payload of the <c>ingest</c> operation of the <c>retrieval</c> capability.</summary>
/// <param name="SchemaVersion">The version of the payload format (currently 1).</param>
/// <param name="CollectionName">The collection the documents go into.</param>
/// <param name="Documents">The documents to index.</param>
/// <param name="EmbeddingModuleName">The embedding module of the collection; null when the caller names none.</param>
/// <param name="EmbeddingModel">The embedding model of the collection; null when the caller names none.</param>
public sealed record RetrievalIngestRequestPayload(
    int SchemaVersion,
    string CollectionName,
    IReadOnlyList<RagDocument> Documents,
    string? EmbeddingModuleName = null,
    string? EmbeddingModel = null);

/// <summary>Wire payload of the response to the <c>ingest</c> operation.</summary>
/// <param name="SchemaVersion">The version of the payload format (currently 1).</param>
/// <param name="Usage">The embedding calls the worker made, for the control plane to record; a failed call carries them too.</param>
public sealed record RetrievalIngestResponsePayload(int SchemaVersion, IReadOnlyList<RetrievalUsage>? Usage = null);

/// <summary>One embedding call a retrieval worker made while answering a request.</summary>
/// <param name="Tokens">The tokens of the call.</param>
/// <param name="ModuleName">The embedding module or provider that served it.</param>
/// <param name="Model">The model that served it, when the provider reports one.</param>
/// <param name="IsEstimated">True when the provider reported no token count and <paramref name="Tokens"/> is an estimate.</param>
public sealed record RetrievalUsage(int Tokens, string? ModuleName, string? Model, bool IsEstimated);
