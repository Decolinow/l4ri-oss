using Lari.AI.Core.Retrieval.Domain;

namespace Lari.AI.Core.Retrieval.Ports;

/// <summary>
/// Generates a factual, evidence-backed description suggestion from
/// extracted document text via a chat model. Isolated from
/// <see cref="IRagDocumentPreviewService"/> so the preview flow works with
/// no LLM configured at all.
/// </summary>
public interface ILlmDescriptionSuggestionService
{
    /// <summary>
    /// Whether a description can actually be generated for the tenant right now (for a chat-model implementation: a chat
    /// client resolves). The preview reports it as <c>llmAvailable</c>, so it must agree with <see cref="GenerateAsync"/>.
    /// </summary>
    ValueTask<bool> IsAvailableAsync(string tenantId, CancellationToken cancellationToken = default)
        => ValueTask.FromResult(true);

    /// <summary>
    /// Asks a chat model for a description of the extracted text, at most <paramref name="maxCharacters"/> long and written in <paramref name="language"/> (<c>null</c> for the document's language).
    /// </summary>
    ValueTask<RagLlmDescriptionResult> GenerateAsync(
        string tenantId,
        string extractedText,
        string suggestedTitle,
        IReadOnlyList<string> suggestedKeywords,
        int maxCharacters,
        string? language,
        int maxInputTokens,
        CancellationToken cancellationToken = default);
}
