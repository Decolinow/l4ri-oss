namespace Lari.AI.Core.Retrieval.Domain;

/// <summary>
/// A preview of how a file would be indexed, kept for a short time so it can be reviewed and then saved.
/// </summary>
/// <param name="PreviewId">Identifier of the preview.</param>
/// <param name="TenantId">Owning tenant.</param>
/// <param name="FileName">Name of the file.</param>
/// <param name="ContentType">Media type of the file.</param>
/// <param name="FileSizeBytes">Size of the file in bytes.</param>
/// <param name="ExtractedCharacterCount">Characters of text extracted from the file.</param>
/// <param name="EstimatedTokenCount">Estimated tokens of the extracted text.</param>
/// <param name="ContentTruncated">Whether the text was cut to fit the preview limits.</param>
/// <param name="ChunkCount">Number of chunks the file would produce.</param>
/// <param name="Chunks">The chunks shown, at most the configured maximum.</param>
/// <param name="Suggestions">Suggested title, keywords and description.</param>
/// <param name="Warnings">Notes about the extraction.</param>
/// <param name="ExpiresAt">When the preview stops being available.</param>
public sealed record RagDocumentPreview(
    Guid PreviewId,
    string TenantId,
    string FileName,
    string ContentType,
    long FileSizeBytes,
    int ExtractedCharacterCount,
    int EstimatedTokenCount,
    bool ContentTruncated,
    int ChunkCount,
    IReadOnlyList<RagChunkPreview> Chunks,
    RagMetadataSuggestions Suggestions,
    IReadOnlyList<string> Warnings,
    DateTimeOffset ExpiresAt);

/// <summary>
/// One chunk in a preview.
/// </summary>
/// <param name="Index">Position of the chunk.</param>
/// <param name="Content">Chunk text, cut to the configured limit.</param>
/// <param name="TokenCount">Tokens in the chunk.</param>
/// <param name="SectionPath">Heading path of the chunk's section; <c>null</c> when none.</param>
/// <param name="IsTruncated">Whether <paramref name="Content"/> was cut.</param>
public sealed record RagChunkPreview(
    int Index,
    string Content,
    int TokenCount,
    string? SectionPath,
    bool IsTruncated);

/// <summary>
/// Metadata suggested for a document from its text.
/// </summary>
/// <param name="SuggestedTitle">Suggested title.</param>
/// <param name="SuggestedKeywords">Suggested keywords.</param>
/// <param name="SuggestedDescription">Suggested description; <c>null</c> when none could be made.</param>
/// <param name="DescriptionSource">Where the description came from, a <see cref="RagDescriptionSource"/> value.</param>
/// <param name="LlmAvailable">Whether a chat model could have written the description.</param>
public sealed record RagMetadataSuggestions(
    string SuggestedTitle,
    IReadOnlyList<string> SuggestedKeywords,
    string? SuggestedDescription,
    string DescriptionSource,
    bool LlmAvailable);
