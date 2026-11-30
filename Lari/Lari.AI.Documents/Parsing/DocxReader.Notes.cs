using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using Lari.AI.Core.Documents.Domain;
using System.Text;
using System.Text.RegularExpressions;
using W = DocumentFormat.OpenXml.Wordprocessing;

namespace Lari.AI.Documents;

// Text that lives outside the body stream: footnotes, endnotes, and the page headers and footers.
internal sealed partial class DocxReader
{
    private readonly List<(string Label, W.FootnoteEndnoteType Note)> _footnotes = [];
    private readonly List<(string Label, W.FootnoteEndnoteType Note)> _endnotes = [];
    private readonly HashSet<(bool Endnote, long Id)> _referencedNotes = [];

    /// <summary>
    /// Writes a <c>[^1]</c> marker (footnotes) or <c>[^e1]</c> (endnotes) where the reference stands. The numbers follow the
    /// order in which the references are read, which is the order a reader sees them; a reference to a note that does not
    /// exist, or to a separator, leaves no marker.
    /// </summary>
    private void AppendNoteMarker(InlineState state, bool endnote, long? id)
    {
        if (id is not { } noteId || !_referencedNotes.Add((endnote, noteId)))
        {
            return;
        }

        var note = endnote
            ? _main.EndnotesPart?.Endnotes?.Elements<W.Endnote>().FirstOrDefault(n => n.Id?.Value == noteId) as W.FootnoteEndnoteType
            : _main.FootnotesPart?.Footnotes?.Elements<W.Footnote>().FirstOrDefault(n => n.Id?.Value == noteId);
        if (note is null || IsSeparator(note))
        {
            _referencedNotes.Remove((endnote, noteId));
            return;
        }

        var list = endnote ? _endnotes : _footnotes;
        var label = (endnote ? "e" : "") + (list.Count + 1);
        list.Add((label, note));
        state.Text.Append("[^").Append(label).Append(']');
    }

    private static bool IsSeparator(W.FootnoteEndnoteType note)
    {
        var type = note.Type?.Value;
        return type == W.FootnoteEndnoteValues.Separator
            || type == W.FootnoteEndnoteValues.ContinuationSeparator
            || type == W.FootnoteEndnoteValues.ContinuationNotice;
    }

    private void AppendNotes()
    {
        AppendNoteSection("Footnotes", _footnotes, _main.FootnotesPart);
        AppendNoteSection("Endnotes", _endnotes, _main.EndnotesPart);
    }

    private void AppendNoteSection(string title, List<(string Label, W.FootnoteEndnoteType Note)> notes, OpenXmlPart? part)
    {
        if (notes.Count == 0 || part is null)
        {
            return;
        }

        var entries = new List<Block>();
        foreach (var (label, note) in notes)
        {
            var text = string.Join(" ", ReadFlow(note, part).Where(line => line.Length > 0));
            if (text.Length > 0)
            {
                entries.Add(new ParagraphBlock($"[^{label}]: {text}"));
            }
        }

        if (entries.Count == 0)
        {
            return;
        }

        // Level 1 starts a fresh section path in the chunker: a note is not filed under whatever heading came last.
        _blocks.Add(new HeadingBlock(1, title));
        _blocks.AddRange(entries);
    }

    // ---- headers and footers ------------------------------------------------------------------------------------

    private void AppendHeadersAndFooters()
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var entries = new List<Block>();

        _dropPageFields = true;
        try
        {
            Collect("Header", _main.HeaderParts.Select(p => (OpenXmlPart: (OpenXmlPart)p, Root: (OpenXmlElement?)p.Header)));
            Collect("Footer", _main.FooterParts.Select(p => (OpenXmlPart: (OpenXmlPart)p, Root: (OpenXmlElement?)p.Footer)));
        }
        finally
        {
            _dropPageFields = false;
        }

        if (entries.Count == 0)
        {
            return;
        }

        _blocks.Add(new HeadingBlock(1, "Headers and footers"));
        _blocks.AddRange(entries);

        void Collect(string kind, IEnumerable<(OpenXmlPart OpenXmlPart, OpenXmlElement? Root)> parts)
        {
            foreach (var (part, root) in parts)
            {
                if (root is null) continue;

                var text = Collapse(string.Join(" ", ReadFlow(root, part).Where(line => line.Length > 0)));
                if (text.Length == 0 || PageLabelOnly().IsMatch(text)) continue;

                // The same header or footer repeats in every section of a long document: keep it once.
                if (seen.Add(kind + "\n" + text))
                {
                    entries.Add(new ParagraphBlock($"[{kind}] {text}"));
                }
            }
        }
    }

    // What is left of "Page 3 of 12" once the page number fields are dropped.
    [GeneratedRegex(@"^(?:page|pagina|página|seite|sur|of|de|von|p\.|[\s/\-–|])*$", RegexOptions.IgnoreCase)]
    private static partial Regex PageLabelOnly();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    private static string Collapse(string text) => Whitespace().Replace(text, " ").Trim();

    private static bool IsPageNumberField(string? instruction)
    {
        if (string.IsNullOrWhiteSpace(instruction)) return false;
        var name = instruction.TrimStart().Split([' ', '\t', '\\'], 2)[0];
        return name.Equals("PAGE", StringComparison.OrdinalIgnoreCase)
            || name.Equals("NUMPAGES", StringComparison.OrdinalIgnoreCase)
            || name.Equals("SECTIONPAGES", StringComparison.OrdinalIgnoreCase)
            || name.Equals("SECTION", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The text lines of a free-flowing container (a note, a header): one per paragraph, one per table row (cells joined
    /// with " / "), and a <c>[Text box]</c> line for each floating box.
    /// </summary>
    private List<string> ReadFlow(OpenXmlElement container, OpenXmlPart part, bool nested = false)
    {
        var lines = new List<string>();
        foreach (var child in container.ChildElements)
        {
            switch (child)
            {
                case W.Paragraph paragraph:
                    lines.Add(ReadParagraphText(paragraph, part, out var boxes));
                    lines.AddRange(boxes.Select(box => $"[Text box] {box}"));
                    break;

                case W.Table table:
                    var rowLines = new List<string>();
                    foreach (var row in table.Elements<W.TableRow>())
                    {
                        var cells = row.Elements<W.TableCell>()
                            .Select(cell => string.Join(" ", ReadFlow(cell, part, nested: true).Where(line => line.Length > 0)))
                            .Where(cell => cell.Length > 0);
                        rowLines.Add(string.Join(" / ", cells));
                    }

                    rowLines.RemoveAll(line => line.Length == 0);
                    if (nested)
                    {
                        // A table inside a cell stays in that cell, marked, as one line: the row it sits in keeps its context.
                        if (rowLines.Count > 0) lines.Add($"(nested table: {string.Join("; ", rowLines)})");
                    }
                    else
                    {
                        lines.AddRange(rowLines);
                    }

                    break;

                case W.SdtBlock sdt when sdt.SdtContentBlock is { } content && !ShowsPlaceholder(sdt.SdtProperties):
                    lines.AddRange(ReadFlow(content, part, nested));
                    break;
            }
        }

        return lines;
    }
}
