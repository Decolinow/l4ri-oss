using System.Text.Json;
using System.Text.RegularExpressions;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Runtime.Agents.Execution.Cli;

namespace Lari.AI.Runtime.Retrieval.Application;

/// <summary>
/// Which retrieved passages an answer cited. A document is cited when its title (with or without the file extension) appears in
/// the answer as whole words, ignoring case and line-internal spacing. When the text after the title, up to a closing bracket or
/// the end of the line, names a page, chunk number or section of passages of that document, only those passages are cited;
/// otherwise all the passages retrieved from it are. A passage whose document is not named is retrieved, not cited.
/// </summary>
internal static partial class AnswerCitationRule
{
    // How far after a title a location is looked for.
    private const int LocationWindow = 160;
    private const int MinTitleLength = 3;

    [GeneratedRegex(@"(?<![\p{L}\p{N}])(?:pages?|pp?\.|p[aá]ginas?|p[aá]gs?\.)\s*(?<from>\d{1,6})(?:\s*[-–]\s*(?<to>\d{1,6}))?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PageMention();

    [GeneratedRegex(@"[^\S\n]+")]
    private static partial Regex Spacing();

    private static string Normalize(string text) => Spacing().Replace(text.Replace("\r\n", "\n", StringComparison.Ordinal), " ");

    public static IReadOnlyList<RetrievedCitation> Select(string answer, IEnumerable<RetrievedCitation> retrieved)
    {
        if (string.IsNullOrWhiteSpace(answer)) return [];
        var text = Normalize(answer);
        var cited = new List<RetrievedCitation>();
        foreach (var document in Distinct(retrieved).GroupBy(passage => passage.DocumentId, StringComparer.Ordinal))
        {
            var passages = document.ToList();
            var windows = passages.Select(passage => passage.Title).Distinct(StringComparer.Ordinal)
                .SelectMany(Names)
                .SelectMany(name => Mentions(text, name))
                .Select(end => Window(text, end))
                .ToList();
            if (windows.Count == 0) continue;
            var located = passages.Where(passage => windows.Any(window => Locates(window, passage))).ToList();
            cited.AddRange(located.Count > 0 ? located : passages);
        }

        return cited;
    }

    /// <summary>Each passage once, in the order it was first retrieved.</summary>
    public static IReadOnlyList<RetrievedCitation> Distinct(IEnumerable<RetrievedCitation> passages)
        => passages.DistinctBy(passage => (passage.DocumentId, passage.ChunkIndex, passage.ContentSha256)).ToList();

    /// <summary>
    /// The passages recorded by the <c>CitationsRecorded</c> events of the run itself (not of delegated children). Their data is the
    /// object the runtime published or, read back from a store, its JSON.
    /// </summary>
    public static IEnumerable<RetrievedCitation> FromEvents(IEnumerable<AgentRunEvent> events, AgentRunId runId)
    {
        foreach (var evt in events)
        {
            if (evt.Type != AgentRunEventType.CitationsRecorded || evt.RunId != runId || evt.SourceRunId is not null) continue;
            var data = JsonSerializer.SerializeToElement(evt.Data);
            if (data.ValueKind != JsonValueKind.Object || !data.TryGetProperty("citations", out var citations)
                || citations.ValueKind != JsonValueKind.Array)
                continue;
            foreach (var citation in citations.EnumerateArray())
            {
                if (Text(citation, "documentId") is not { } documentId) continue;
                yield return new RetrievedCitation(
                    documentId, Text(citation, "chunkIndex") ?? string.Empty, Text(citation, "title") ?? string.Empty,
                    Text(citation, "sectionPath"), Text(citation, "contentSha256") ?? string.Empty, Text(citation, "pages"));
            }
        }
    }

    private static string? Text(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value)
           && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static IEnumerable<string> Names(string title)
    {
        var name = Normalize(title).Trim();
        if (name.Length >= MinTitleLength) yield return name;
        var extension = Path.GetExtension(name);
        if (extension.Length is > 1 and <= 6 && extension.Skip(1).All(char.IsLetterOrDigit) && name.Length - extension.Length >= MinTitleLength)
            yield return name[..^extension.Length];
    }

    // The positions right after each whole-word occurrence of the value.
    private static IEnumerable<int> Mentions(string text, string value)
    {
        for (var at = text.IndexOf(value, StringComparison.OrdinalIgnoreCase); at >= 0;
             at = text.IndexOf(value, at + 1, StringComparison.OrdinalIgnoreCase))
        {
            var end = at + value.Length;
            if ((at == 0 || !char.IsLetterOrDigit(text[at - 1])) && (end == text.Length || !char.IsLetterOrDigit(text[end])))
                yield return end;
        }
    }

    private static string Window(string text, int start)
    {
        var length = Math.Min(LocationWindow, text.Length - start);
        var end = text.AsSpan(start, length).IndexOfAny(']', '\n');
        return text.Substring(start, end < 0 ? length : end);
    }

    private static bool Locates(string window, RetrievedCitation passage)
    {
        if (Range(passage.Pages) is var (first, last) && PageMention().Matches(window).Any(match =>
            {
                var from = int.Parse(match.Groups["from"].Value, System.Globalization.CultureInfo.InvariantCulture);
                var to = match.Groups["to"].Success
                    ? int.Parse(match.Groups["to"].Value, System.Globalization.CultureInfo.InvariantCulture) : from;
                return from <= last && to >= first;
            }))
            return true;
        if (passage.ChunkIndex.Length > 0 && Mentions(window, "chunk " + passage.ChunkIndex).Any())
            return true;
        if (string.IsNullOrWhiteSpace(passage.SectionPath)) return false;
        var section = Normalize(passage.SectionPath).Trim();
        var leaf = section[(section.LastIndexOf('>') + 1)..].Trim();
        return Mentions(window, section).Any() || (leaf.Length >= MinTitleLength && Mentions(window, leaf).Any());
    }

    private static (int First, int Last)? Range(string? pages)
    {
        var parts = pages?.Split('-');
        return parts is { Length: > 0 }
               && int.TryParse(parts[0], out var first) && int.TryParse(parts[^1], out var last) ? (first, last) : null;
    }
}
