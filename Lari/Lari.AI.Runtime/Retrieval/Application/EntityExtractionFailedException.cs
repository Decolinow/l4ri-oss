namespace Lari.AI.Runtime.Retrieval.Application;

/// <summary>
/// Thrown when entity extraction fails for a document whose collection indexes a graph. The ingestion ends
/// <c>Failed</c> and the document never appears in search.
/// </summary>
public sealed class EntityExtractionFailedException : Exception
{
    /// <summary>Stable reason stored in the document's error field.</summary>
    public const string Reason = "entity_extraction_failed";

    /// <summary>Creates the exception with the failure that stopped the extraction.</summary>
    public EntityExtractionFailedException(Exception innerException)
        : base(Reason, innerException)
    {
    }
}
