namespace Lari.AI.Core.Retrieval.Domain;

/// <summary>
/// Thrown when the text of a document, or the number of chunks it produces, is above the ingestion limits
/// (<c>Rag:Ingestion:MaxContentCharacters</c> and <c>Rag:Ingestion:MaxChunksPerDocument</c>). It is an
/// <see cref="ArgumentException"/>, so an ingestion that hits it is not retried. The administrator API answers it with 413 and
/// the code <see cref="Code"/>.
/// </summary>
public sealed class RagDocumentTooLargeException : ArgumentException
{
    /// <summary>Stable error code of the API answer.</summary>
    public const string Code = "rag_document_too_large";

    /// <summary>Creates the exception for a limit that was exceeded.</summary>
    /// <param name="limitName">What is limited: <c>characters</c> or <c>chunks</c>.</param>
    /// <param name="actual">The size of the document.</param>
    /// <param name="limit">The limit.</param>
    public RagDocumentTooLargeException(string limitName, long actual, long limit)
        : base($"The document is too large: {actual:N0} {limitName} exceed the limit of {limit:N0}. Split it into smaller documents.")
    {
        LimitName = limitName;
        Actual = actual;
        Limit = limit;
    }

    /// <summary>What is limited: <c>characters</c> or <c>chunks</c>.</summary>
    public string LimitName { get; }

    /// <summary>The size of the document.</summary>
    public long Actual { get; }

    /// <summary>The limit that was exceeded.</summary>
    public long Limit { get; }
}
