using System.Text.Json;
using System.Text.RegularExpressions;

namespace Lari.Samples.Common;

/// <summary>One passage of a <c>search_knowledge_base</c> result, read from its data-only envelope.</summary>
/// <param name="Rank">1-based rank, best first.</param>
/// <param name="DocumentId">The document id as text (feed it to <c>search_document</c>).</param>
/// <param name="Chunk">The chunk index inside the document.</param>
/// <param name="Title">The document title.</param>
/// <param name="Section">The section path (<c>null</c> when the chunk has none).</param>
/// <param name="Page">The page label such as <c>3</c> or <c>3-4</c> (<c>null</c> when the chunk recorded no page).</param>
/// <param name="Content">The passage text.</param>
public sealed record RagPassage(int Rank, string DocumentId, int Chunk, string Title, string? Section, string? Page, string Content);

/// <summary>One match of a <c>search_document</c> result.</summary>
/// <param name="Rank">1-based rank inside the document.</param>
/// <param name="ChunkIndex">The chunk index (<c>null</c> when the result had none).</param>
/// <param name="Section">The section path (empty when none).</param>
/// <param name="Pages">The page label such as <c>3</c> or <c>3-4</c> (<c>null</c> when none).</param>
/// <param name="Content">The passage text.</param>
public sealed record RagDocumentMatch(int Rank, int? ChunkIndex, string Section, string? Pages, string Content);

/// <summary>
/// Parsers for what the built-in retrieval tools return, so an example (and a scripted model) can read the passages
/// without guessing at text. The formats are the ones documented in <c>docs/runtime/built-in-tools.md</c> and
/// <c>docs/rag/index.md</c>.
/// </summary>
public static class RagToolResults
{
    // A JSON string literal: quote, then any non-quote non-backslash character or an escape, then a quote.
    private const string Str = "\"(?:[^\"\\\\]|\\\\.)*\"";

    private static readonly Regex PassageLine = new(
        $"^- rank=(?<rank>\\d+); documentId=(?<doc>{Str}); chunk=(?<chunk>\\d+); title=(?<title>{Str})"
        + $"(?:; section=(?<section>{Str}))?(?:; page=(?<page>{Str}))?(?:; scores=(?<scores>{Str}))?; content=(?<content>{Str})$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>
    /// Reads the lines between <c>&lt;PASSAGES&gt;</c> and <c>&lt;/PASSAGES&gt;</c> of a <c>search_knowledge_base</c> result.
    /// A result without that block ("No relevant information found...", an access denial) has no passages. A line that
    /// does not match the documented shape is ignored rather than guessed at.
    /// </summary>
    public static IReadOnlyList<RagPassage> ParsePassages(string toolResult)
    {
        ArgumentNullException.ThrowIfNull(toolResult);
        var start = toolResult.IndexOf("<PASSAGES>", StringComparison.Ordinal);
        var end = toolResult.LastIndexOf("</PASSAGES>", StringComparison.Ordinal);
        if (start < 0 || end <= start)
        {
            return [];
        }

        var passages = new List<RagPassage>();
        foreach (var line in toolResult[(start + "<PASSAGES>".Length)..end].Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var match = PassageLine.Match(line);
            if (!match.Success)
            {
                continue;
            }

            passages.Add(new RagPassage(
                int.Parse(match.Groups["rank"].Value, System.Globalization.CultureInfo.InvariantCulture),
                Unquote(match.Groups["doc"].Value),
                int.Parse(match.Groups["chunk"].Value, System.Globalization.CultureInfo.InvariantCulture),
                Unquote(match.Groups["title"].Value),
                match.Groups["section"].Success ? Unquote(match.Groups["section"].Value) : null,
                match.Groups["page"].Success ? Unquote(match.Groups["page"].Value) : null,
                Unquote(match.Groups["content"].Value)));
        }

        return passages;
    }

    /// <summary>Reads the <c>matches</c> of a <c>search_document</c> result (JSON); an access denial or other text has none.</summary>
    public static IReadOnlyList<RagDocumentMatch> ParseDocumentMatches(string toolResult)
    {
        ArgumentNullException.ThrowIfNull(toolResult);
        try
        {
            using var document = JsonDocument.Parse(toolResult);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("matches", out var matches)
                || matches.ValueKind != JsonValueKind.Array)
            {
                return [];
            }

            return matches.EnumerateArray()
                .Select(match => new RagDocumentMatch(
                    match.TryGetProperty("rank", out var rank) ? rank.GetInt32() : 0,
                    match.TryGetProperty("chunkIndex", out var chunk) && chunk.ValueKind == JsonValueKind.Number ? chunk.GetInt32() : null,
                    match.TryGetProperty("sectionPath", out var section) ? section.GetString() ?? string.Empty : string.Empty,
                    match.TryGetProperty("pages", out var pages) ? pages.GetString() : null,
                    match.TryGetProperty("content", out var content) ? content.GetString() ?? string.Empty : string.Empty))
                .ToList();
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static string Unquote(string literal) => JsonSerializer.Deserialize<string>(literal) ?? string.Empty;
}
