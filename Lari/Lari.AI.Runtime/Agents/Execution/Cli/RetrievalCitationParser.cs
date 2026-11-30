using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Lari.AI.Runtime.Agents.Execution.Cli;

/// <summary>One passage a retrieval tool handed to the attempt: where it came from and a hash of what was shown.</summary>
public sealed record RetrievedCitation(string DocumentId, string ChunkIndex, string Title, string? SectionPath, string ContentSha256, string? Pages = null);

/// <summary>
/// Derives citations from the result of the host's own <c>search_knowledge_base</c> tool. The runtime builds them from the
/// authorized tool result, so a CLI cannot invent or alter a citation: it only ever sees (and can only be credited with)
/// passages the retrieval tool actually returned for this run's tenant and user.
/// </summary>
public static partial class RetrievalCitationParser
{
    /// <summary>Name of the knowledge base search tool whose results are parsed.</summary>
    public const string ToolName = "search_knowledge_base";
    /// <summary>Most citations taken from one call.</summary>
    public const int MaxCitationsPerCall = 20;

    private const string JsonString = @"""(?:[^""\\]|\\.)*""";

    // One passage line of the data-only envelope: every text field is a JSON string (the chunk is a bare number
    // when numeric), with the optional section, page and scores between the title and the content, in that order.
    [GeneratedRegex(
        @"^- rank=\d+; documentId=(?<doc>" + JsonString + @"); chunk=(?<chunk>" + JsonString + @"|\d+); title=(?<title>" + JsonString + @")"
        + @"(?:; section=(?<section>" + JsonString + @"))?(?:; page=(?<page>" + JsonString + @"))?(?:; scores=" + JsonString + @")?; content=(?<body>" + JsonString + @")$",
        RegexOptions.CultureInvariant)]
    private static partial Regex Line();

    private static string Decode(string json) => JsonSerializer.Deserialize<string>(json) ?? string.Empty;

    /// <summary>Name of the document search tool whose results are parsed.</summary>
    public const string DocumentSearchToolName = "search_document";

    /// <summary>
    /// Citations from <c>search_document</c>. That tool serializes an object (<c>documentId</c>, <c>Title</c> and a <c>matches</c>
    /// array of <c>chunkIndex</c>, <c>sectionPath</c>, <c>content</c>), so the structure is read with a JSON parser instead of text
    /// patterns. Anything that is not that shape (for example an access-denied sentence) yields no citation.
    /// </summary>
    public static IReadOnlyList<RetrievedCitation> ParseDocumentSearch(string toolResult)
    {
        var citations = new List<RetrievedCitation>();
        if (string.IsNullOrWhiteSpace(toolResult) || toolResult[0] != '{') return citations;
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(toolResult);
            var root = document.RootElement;
            if (root.ValueKind != System.Text.Json.JsonValueKind.Object
                || !root.TryGetProperty("documentId", out var id) || id.ValueKind != System.Text.Json.JsonValueKind.String
                || string.IsNullOrEmpty(id.GetString())
                || !root.TryGetProperty("matches", out var matches) || matches.ValueKind != System.Text.Json.JsonValueKind.Array)
                return citations;
            var title = root.TryGetProperty("Title", out var titleValue) && titleValue.ValueKind == System.Text.Json.JsonValueKind.String
                ? titleValue.GetString() ?? string.Empty : string.Empty;
            foreach (var match in matches.EnumerateArray())
            {
                if (match.ValueKind != System.Text.Json.JsonValueKind.Object
                    || !match.TryGetProperty("content", out var content) || content.ValueKind != System.Text.Json.JsonValueKind.String)
                    continue;
                var section = match.TryGetProperty("sectionPath", out var sectionValue) && sectionValue.ValueKind == System.Text.Json.JsonValueKind.String
                    ? sectionValue.GetString() : null;
                var chunk = match.TryGetProperty("chunkIndex", out var chunkValue)
                    && chunkValue.ValueKind is System.Text.Json.JsonValueKind.Number or System.Text.Json.JsonValueKind.String
                    ? chunkValue.ToString() : string.Empty;
                var pages = match.TryGetProperty("pages", out var pagesValue) && pagesValue.ValueKind == System.Text.Json.JsonValueKind.String
                    && !string.IsNullOrWhiteSpace(pagesValue.GetString())
                    ? pagesValue.GetString() : null;
                citations.Add(new RetrievedCitation(
                    id.GetString()!, chunk, title, string.IsNullOrWhiteSpace(section) ? null : section,
                    Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content.GetString()!))), pages));
                if (citations.Count >= MaxCitationsPerCall) break;
            }
        }
        catch (System.Text.Json.JsonException) { citations.Clear(); }
        return citations;
    }

    /// <summary>Extracts the citations from the result text of a search tool call.</summary>
    public static IReadOnlyList<RetrievedCitation> Parse(string toolResult)
    {
        var citations = new List<RetrievedCitation>();
        if (string.IsNullOrWhiteSpace(toolResult)) return citations;
        // Only the lines between the envelope tags are passages; the tool emits the closing tag once and a
        // document cannot forge it, so nothing outside the data block is ever read as a citation.
        var lines = toolResult.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var start = Array.IndexOf(lines, "<PASSAGES>");
        var end = Array.IndexOf(lines, "</PASSAGES>");
        if (start < 0 || end <= start) return citations;
        for (var index = start + 1; index < end; index++)
        {
            var match = Line().Match(lines[index]);
            if (!match.Success) continue;
            var documentId = Decode(match.Groups["doc"].Value);
            if (documentId.Length == 0 || documentId == "-") continue;
            var chunk = match.Groups["chunk"].Value;
            citations.Add(new RetrievedCitation(
                documentId,
                chunk.StartsWith('"') ? Decode(chunk) : chunk,
                Decode(match.Groups["title"].Value),
                match.Groups["section"].Success ? Decode(match.Groups["section"].Value).Trim() : null,
                Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Decode(match.Groups["body"].Value)))),
                match.Groups["page"].Success ? Decode(match.Groups["page"].Value).Trim() : null));
            if (citations.Count >= MaxCitationsPerCall) break;
        }
        return citations;
    }
}
