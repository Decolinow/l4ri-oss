using Lari.AI.Core.Documents.Domain;
using System.Globalization;
using System.Text;
using W = DocumentFormat.OpenXml.Wordprocessing;

namespace Lari.AI.Documents;

// Review comments (only when DocxParseOptions.IncludeComments is set).
internal sealed partial class DocxReader
{
    private readonly List<(string Label, W.Comment Comment)> _comments = [];
    private readonly HashSet<string> _referencedComments = [];
    private readonly Dictionary<string, StringBuilder> _anchors = [];
    private readonly Dictionary<string, int> _openRanges = [];
    private int _paragraphDepth;

    private void BeginCommentRange(InlineState state, string? id)
    {
        if (id is not null)
        {
            _openRanges[id] = state.Text.Length;
        }
    }

    private void EndCommentRange(InlineState state, string? id)
    {
        if (id is null || !_openRanges.Remove(id, out var start))
        {
            return;
        }

        AppendAnchor(id, state.Text, start);
    }

    // A range that crosses the end of a paragraph keeps what the paragraph held and continues in the next one.
    private void FlushOpenRanges(InlineState state)
    {
        if (_paragraphDepth > 0)
        {
            return;
        }

        foreach (var id in _openRanges.Keys.ToList())
        {
            AppendAnchor(id, state.Text, _openRanges[id]);
            _openRanges[id] = 0;
        }
    }

    private void AppendAnchor(string id, StringBuilder text, int start)
    {
        if (start >= text.Length)
        {
            return;
        }

        if (!_anchors.TryGetValue(id, out var anchor))
        {
            _anchors[id] = anchor = new StringBuilder();
        }

        if (anchor.Length > 0)
        {
            anchor.Append(' ');
        }

        anchor.Append(text.ToString(start, text.Length - start).Trim());
    }

    private void AppendCommentMarker(InlineState state, string? id)
    {
        if (id is null || !_referencedComments.Add(id))
        {
            return;
        }

        var comment = _main.WordprocessingCommentsPart?.Comments?.Elements<W.Comment>().FirstOrDefault(c => c.Id?.Value == id);
        if (comment is null)
        {
            _referencedComments.Remove(id);
            return;
        }

        var label = "c" + (_comments.Count + 1);
        _comments.Add((label, comment));
        state.Text.Append("[^").Append(label).Append(']');
    }

    private void AppendComments()
    {
        if (_comments.Count == 0 || _main.WordprocessingCommentsPart is not { } part)
        {
            return;
        }

        var entries = new List<Block>();
        foreach (var (label, comment) in _comments)
        {
            var text = string.Join(" ", ReadFlow(comment, part).Where(line => line.Length > 0));
            if (text.Length == 0)
            {
                continue;
            }

            var who = string.IsNullOrWhiteSpace(comment.Author?.Value) ? "" : comment.Author!.Value!.Trim();
            var when = comment.Date?.Value is { } date ? date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : "";
            var byline = (who, when) switch
            {
                ("", "") => "",
                (_, "") => $" {who}:",
                ("", _) => $" ({when}):",
                _ => $" {who} ({when}):"
            };
            var anchor = comment.Id?.Value is { } id && _anchors.TryGetValue(id, out var anchored) && anchored.Length > 0
                ? $" (on: \"{anchored}\")"
                : "";
            entries.Add(new ParagraphBlock($"[^{label}]:{byline} {text}{anchor}"));
        }

        if (entries.Count == 0)
        {
            return;
        }

        _blocks.Add(new HeadingBlock(1, "Comments"));
        _blocks.AddRange(entries);
    }
}
