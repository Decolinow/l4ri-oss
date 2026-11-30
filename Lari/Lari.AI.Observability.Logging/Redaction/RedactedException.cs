namespace Lari.AI.Observability.Logging.Redaction;

/// <summary>
/// Stand-in for an exception whose text contained secrets or PII. Sinks see
/// the scrubbed message, the scrubbed full text (including inner exceptions
/// and stack trace) and the name of the original type.
/// </summary>
public sealed class RedactedException : Exception
{
    private readonly string _fullText;

    /// <summary>Creates the exception from the original type name and the scrubbed message and full text.</summary>
    public RedactedException(string originalTypeName, string message, string fullText, Exception? innerException)
        : base(message, innerException)
    {
        OriginalTypeName = originalTypeName;
        _fullText = fullText;
    }

    /// <summary>Name of the type of the original exception.</summary>
    public string OriginalTypeName { get; }

    /// <inheritdoc />
    public override string StackTrace => string.Empty;

    /// <inheritdoc />
    public override string ToString() => _fullText;
}
