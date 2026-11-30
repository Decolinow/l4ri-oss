namespace Lari.AI.Core.Retrieval.Domain;

/// <summary>
/// Raw output of an <see cref="Ports.ILlmDescriptionSuggestionService"/> call,
/// before the preview id/source are attached by the orchestrating service.
/// </summary>
public sealed record RagLlmDescriptionResult(
    string Description,
    double Confidence,
    IReadOnlyList<string> Evidence,
    string Model,
    int InputTokens,
    int OutputTokens);

/// <summary>
/// Response of <see cref="Ports.IRagDocumentPreviewService.GenerateDescriptionAsync"/>,
/// carrying the suggested description, a confidence in the range 0 to 1, the evidence it is based on, the model
/// that produced it and the token counts of the call.
/// </summary>
public sealed record RagDescriptionSuggestionResult(
    Guid PreviewId,
    string Description,
    double Confidence,
    IReadOnlyList<string> Evidence,
    string Model,
    string Source,
    int InputTokens,
    int OutputTokens);

/// <summary>No preview exists for this id/tenant (404 PreviewNotFound).</summary>
public sealed class RagPreviewNotFoundException(Guid previewId)
    : Exception($"Preview '{previewId}' was not found.")
{
    /// <summary>The preview that was not found.</summary>
    public Guid PreviewId { get; } = previewId;
}

/// <summary>The preview existed but its TTL has elapsed (409 PreviewExpired).</summary>
public sealed class RagPreviewExpiredException(Guid previewId)
    : Exception($"Preview '{previewId}' has expired.")
{
    /// <summary>The preview that expired.</summary>
    public Guid PreviewId { get; } = previewId;
}

/// <summary>
/// The preview's collection or fingerprint (file bytes + chunking config) no
/// longer matches what is being saved — the file, chunking options, or
/// target collection changed since the preview was created. The caller must request a new preview; the save
/// must never silently index different content/chunks than what was
/// reviewed.
/// </summary>
public sealed class RagPreviewMismatchException(Guid previewId)
    : Exception($"Preview '{previewId}' no longer matches the file or chunking options being saved.")
{
    /// <summary>The preview that no longer matches.</summary>
    public Guid PreviewId { get; } = previewId;
}

/// <summary>No chat client is configured/available for this tenant (409 LlmNotConfigured).</summary>
public sealed class LlmDescriptionUnavailableException(string message) : Exception(message);

/// <summary>The model response failed schema/size validation (502 LlmResponseInvalid).</summary>
public sealed class LlmDescriptionInvalidException(string message) : Exception(message);
