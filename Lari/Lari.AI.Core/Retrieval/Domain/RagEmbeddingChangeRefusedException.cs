namespace Lari.AI.Core.Retrieval.Domain;

/// <summary>
/// Raised when the embedding module or model of a collection that already holds documents is changed.
/// Old chunks keep vectors from the old model, so the change is refused until the documents are removed or
/// re-indexed into a new collection. A host maps it to a conflict answer carrying <see cref="ErrorCode"/>.
/// </summary>
public sealed class RagEmbeddingChangeRefusedException : InvalidOperationException
{
    /// <summary>The stable error code an API answer carries for this refusal.</summary>
    public const string ErrorCode = "rag_embedding_change_refused";

    /// <summary>Creates the exception with the reason the change of embedding model was refused.</summary>
    public RagEmbeddingChangeRefusedException(string message)
        : base(message)
    {
    }
}
