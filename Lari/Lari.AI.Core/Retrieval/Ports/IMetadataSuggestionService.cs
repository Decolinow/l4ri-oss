using Lari.AI.Core.Retrieval.Domain;

namespace Lari.AI.Core.Retrieval.Ports;

/// <summary>
/// Produces deterministic title/keyword suggestions from extracted document
/// text, without calling an LLM. Never invents terms with no evidence in the
/// content.
/// </summary>
public interface IMetadataSuggestionService
{
    /// <summary>
    /// Suggests a title, keywords and a description for a file from its text, without calling a model.
    /// </summary>
    RagMetadataSuggestionResult Suggest(
        string fileName,
        string extractedText,
        int maxKeywords,
        bool llmAvailable);
}

/// <summary>The suggestions with the warnings the analysis produced.</summary>
public sealed record RagMetadataSuggestionResult(
    RagMetadataSuggestions Suggestions,
    IReadOnlyList<string> Warnings);
