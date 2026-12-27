using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using Lari.AI.Core.Documents.Domain;
using System.Text;
using System.Text.RegularExpressions;
using W = DocumentFormat.OpenXml.Wordprocessing;

namespace Lari.AI.Documents;

/// <summary>
/// Reads the WordprocessingML of one package into blocks. It walks the markup itself instead of taking
/// <c>InnerText</c>, because <c>InnerText</c> glues words around tabs and line breaks, prints field instructions, repeats
/// the text of a text box (DrawingML and its VML fallback) and silently skips everything that is not a plain run.
/// </summary>
internal sealed partial class DocxReader
{
    private readonly MainDocumentPart _main;
    private readonly DocxParseOptions _options;
    private readonly CancellationToken _cancellationToken;
    private readonly DocxStyles _styles;
    private readonly List<Block> _blocks = [];
    private readonly Stack<FieldState> _fields = new();
    private bool _dropPageFields;
    private readonly DocxNumbering _numbering;
    private readonly Dictionary<int, int> _orderedCount = [];
    private int _listNumId;

    // A run of consecutive paragraphs or list items grows one block. Its content is collected here and not copied into a
    // new block for each element, which would cost the square of the length of the run.
    private readonly StringBuilder _run = new();
    private int _runIndex = -1;
    private List<string> _items = [];
    private List<int> _levels = [];

    public DocxReader(MainDocumentPart main, DocxParseOptions options, CancellationToken cancellationToken)
    {
        _main = main;
        _options = options;
        _cancellationToken = cancellationToken;
        _styles = DocxStyles.Load(main);
        _numbering = DocxNumbering.Load(main);
    }

    /// <summary>Called after each body element; lets a test act in the middle of the read.</summary>
    internal Action? ElementRead { get; init; }

    public IReadOnlyList<Block> Read()
    {
        if (_main.Document?.Body is { } body)
        {
            ReadBlocks(body, _main);
        }

        CloseParagraphRun();

        // Text that lives outside the body stream goes after it, each kind under its own heading, so that it is
        // searchable but never reads as part of the paragraph next to the reference.
        AppendNotes();
        if (_options.IncludeComments)
        {
            AppendComments();
        }

        if (_options.IncludeHeadersAndFooters)
        {
            AppendHeadersAndFooters();
        }

        return _blocks;
    }

    // ---- block level --------------------------------------------------------------------------------------------

    private void ReadBlocks(OpenXmlElement container, OpenXmlPart part)
    {
        foreach (var element in container.ChildElements)
        {
            _cancellationToken.ThrowIfCancellationRequested();

            switch (element)
            {
                case W.Paragraph paragraph:
                    ReadParagraph(paragraph, part);
                    break;
                case W.Table table:
                    _blocks.Add(ReadTable(table, part));
                    break;
                case W.SdtBlock sdt:
                    // Content controls wrap tables of contents, cover pages and form fields. A control that still shows
                    // its placeholder ("Click here to enter text") holds no content of the author.
                    if (!ShowsPlaceholder(sdt.SdtProperties) && sdt.SdtContentBlock is { } content)
                    {
                        ReadBlocks(content, part);
                    }

                    break;
                case W.CustomXmlBlock custom:
                    ReadBlocks(custom, part);
                    break;
            }

            ElementRead?.Invoke();
        }
    }

    private void ReadParagraph(W.Paragraph paragraph, OpenXmlPart part)
    {
        var text = ReadParagraphText(paragraph, part, out var textBoxes);

        if (!string.IsNullOrWhiteSpace(text))
        {
            if (_styles.ResolveHeadingLevel(paragraph) is { } headingLevel)
            {
                _blocks.Add(new HeadingBlock(headingLevel, text));
            }
            else if (ResolveListItem(paragraph) is { } listItem)
            {
                AddListItem(listItem.NumId, listItem.Level, text);
            }
            else if (_blocks.Count > 0 && _blocks[^1] is ParagraphBlock lastParagraph)
            {
                if (_runIndex != _blocks.Count - 1)
                {
                    CloseParagraphRun();
                    _runIndex = _blocks.Count - 1;
                    _run.Append(lastParagraph.Text);
                }

                _run.Append('\n').Append(text);
            }
            else
            {
                _blocks.Add(new ParagraphBlock(text));
            }
        }

        // A text box floats beside its anchor paragraph. It is emitted right after that paragraph as a block of its own
        // with a visible marker, so its words are searchable and never read as a sentence of the surrounding text.
        foreach (var box in textBoxes)
        {
            _blocks.Add(new ParagraphBlock($"[Text box] {box}"));
        }
    }

    private void CloseParagraphRun()
    {
        if (_runIndex >= 0)
        {
            _blocks[_runIndex] = new ParagraphBlock(_run.ToString());
            _run.Clear();
            _runIndex = -1;
        }
    }

    // The list a paragraph belongs to: the numbering on the paragraph, else the one its style applies. numId 0 means "no
    // numbering": the paragraph only carries the reference to switch the style's list off.
    private (int NumId, int Level)? ResolveListItem(W.Paragraph paragraph)
    {
        var numbering = paragraph.ParagraphProperties?.NumberingProperties;
        var numId = numbering?.NumberingId?.Val?.Value;
        var level = numbering?.NumberingLevelReference?.Val?.Value;
        if (numId is null)
        {
            var (styleNumId, styleLevel) = _styles.ResolveNumbering(paragraph.ParagraphProperties?.ParagraphStyleId?.Val?.Value);
            numId = styleNumId;
            level ??= styleLevel;
        }

        return numId is null or 0 ? null : (numId.Value, Math.Max(0, level ?? 0));
    }

    private void AddListItem(int numId, int level, string text)
    {
        var ordered = _numbering.IsOrdered(numId, level);
        if (_blocks.Count > 0 && _blocks[^1] is ListBlock last && ContinuesList(last, numId, level, ordered))
        {
            // The last list block of the body holds these two lists, so it grows with them.
            _items.Add(text);
            _levels.Add(level);
        }
        else
        {
            // A numbered list that continues after a paragraph keeps counting (same numbering instance, same counter).
            var start = ordered && level == 0 ? _numbering.StartOf(numId, 0) + _orderedCount.GetValueOrDefault(numId) : 1;
            _items = [text];
            _levels = [level];
            _blocks.Add(new ListBlock(ordered, _items) { Levels = _levels, StartAt = start });
            _listNumId = numId;
        }

        if (ordered && level == 0)
        {
            _orderedCount[numId] = _orderedCount.GetValueOrDefault(numId) + 1;
        }
    }

    // A nested item belongs to the list it sits in. A top-level item continues the list when it is the same kind and,
    // for numbered lists, the same numbering instance. Bullets of different instances are merged, as every bullet run was.
    private bool ContinuesList(ListBlock last, int numId, int level, bool ordered)
        => level > 0 || (last.IsOrdered == ordered && (!ordered || _listNumId == numId));

    // ---- tables -------------------------------------------------------------------------------------------------

    // Word itself stops at 63 columns. The span of a cell and the count of skipped grid columns come from the file, so a table is
    // never padded past this width, whatever the markup claims.
    private const int MaxTableColumns = 256;

    private TableBlock ReadTable(W.Table table, OpenXmlPart part)
    {
        var grid = new List<List<string>>();
        // The text of the cell that opened a vertical merge, per column: the cells that continue it repeat that text, so
        // every row line of the Markdown table stands on its own when a chunk starts in the middle of the table.
        var merged = new Dictionary<int, string>();

        foreach (var row in table.Elements<W.TableRow>())
        {
            _cancellationToken.ThrowIfCancellationRequested();
            var cells = new List<string>();
            var column = 0;
            for (var skipped = Math.Min(row.TableRowProperties?.GetFirstChild<W.GridBefore>()?.Val?.Value ?? 0, MaxTableColumns); skipped > 0; skipped--)
            {
                cells.Add("");
                column++;
            }

            foreach (var cell in row.Elements<W.TableCell>())
            {
                if (column >= MaxTableColumns)
                {
                    break;
                }

                var properties = cell.TableCellProperties;
                var span = Math.Clamp(properties?.GridSpan?.Val?.Value ?? 1, 1, Math.Max(1, MaxTableColumns - column));
                var verticalMerge = properties?.VerticalMerge;

                string text;
                if (verticalMerge is not null && (verticalMerge.Val is null || verticalMerge.Val.Value == W.MergedCellValues.Continue))
                {
                    text = merged.GetValueOrDefault(column, "");
                }
                else
                {
                    text = ReadCellText(cell, part);
                    if (verticalMerge is not null) merged[column] = text; else merged.Remove(column);
                }

                // A horizontally merged cell is one cell of the markup that covers several columns: pad with empty cells
                // so every row has the same number of columns and the values stay under their headers.
                cells.Add(text);
                for (var i = 1; i < span; i++) cells.Add("");
                column += span;
            }

            grid.Add(cells);
        }

        if (grid.Count == 0) return new TableBlock([], []);
        return new TableBlock(grid[0], grid.Skip(1).Select(row => (IReadOnlyList<string>)row).ToList());
    }

    private string ReadCellText(W.TableCell cell, OpenXmlPart part)
        => EscapeCell(string.Join(" ", ReadFlow(cell, part, nested: true).Where(line => line.Length > 0)));

    private static string EscapeCell(string text)
        => text.Replace("|", "\\|").Replace("\r", " ").Replace("\n", " ").Trim();

    // ---- inline level -------------------------------------------------------------------------------------------

    private string ReadParagraphText(W.Paragraph paragraph, OpenXmlPart part, out List<string> textBoxes)
    {
        var state = new InlineState(part);
        _paragraphDepth++;
        try
        {
            ReadInline(paragraph, state);
        }
        finally
        {
            _paragraphDepth--;
        }

        if (_options.IncludeComments)
        {
            FlushOpenRanges(state);
        }

        textBoxes = state.TextBoxes;
        return state.Text.ToString().Trim();
    }

    private void ReadInline(OpenXmlElement parent, InlineState state)
    {
        foreach (var child in parent.ChildElements)
        {
            switch (child)
            {
                case W.Run run:
                    ReadRun(run, state);
                    break;

                case W.Hyperlink hyperlink:
                    ReadHyperlink(hyperlink, state);
                    break;

                case W.CommentRangeStart rangeStart when _options.IncludeComments:
                    BeginCommentRange(state, rangeStart.Id?.Value);
                    break;

                case W.CommentRangeEnd rangeEnd when _options.IncludeComments:
                    EndCommentRange(state, rangeEnd.Id?.Value);
                    break;

                case W.InsertedRun or W.MoveToRun:
                    // Inserted text is part of the document as it reads with the changes accepted.
                    ReadInline(child, state);
                    break;

                case W.DeletedRun or W.MoveFromRun:
                    ReadDeletion(child, state);
                    break;

                case W.SdtRun sdt:
                    if (!ShowsPlaceholder(sdt.SdtProperties) && sdt.SdtContentRun is { } content)
                    {
                        ReadInline(content, state);
                    }

                    break;

                case W.SimpleField field:
                    ReadSimpleField(field, state);
                    break;

                case OpenXmlUnknownElement { LocalName: "smartTag" } smartTag:
                    // The SDK has no typed smart tag: its runs arrive untyped, so only their text can be read.
                    state.Text.Append(smartTag.InnerText);
                    break;

                case W.CustomXmlRun:
                    ReadInline(child, state);
                    break;
            }
        }
    }

    private void ReadDeletion(OpenXmlElement deletion, InlineState state)
    {
        if (!_options.IncludeTrackedDeletions)
        {
            return;
        }

        var start = state.Text.Length;
        ReadInline(deletion, state);
        if (state.Text.Length > start)
        {
            state.Text.Insert(start, "~~").Append("~~");
        }
    }

    private void ReadHyperlink(W.Hyperlink hyperlink, InlineState state)
    {
        var start = state.Text.Length;
        ReadInline(hyperlink, state);

        var linkId = hyperlink.Id?.Value;
        if (linkId is null || state.Text.Length == start)
        {
            return;
        }

        var relationship = state.Part.HyperlinkRelationships.FirstOrDefault(r => r.Id == linkId);
        var url = relationship?.Uri.ToString();
        if (!string.IsNullOrWhiteSpace(url))
        {
            WrapAsLink(state.Text, start, url);
        }
    }

    private void ReadSimpleField(W.SimpleField field, InlineState state)
    {
        if (_dropPageFields && IsPageNumberField(field.Instruction?.Value))
        {
            return;
        }

        var start = state.Text.Length;
        ReadInline(field, state);
        if (state.Text.Length > start && ExternalHyperlinkTarget(field.Instruction?.Value) is { } url)
        {
            WrapAsLink(state.Text, start, url);
        }
    }

    private static void WrapAsLink(StringBuilder text, int start, string url)
    {
        var label = text.ToString(start, text.Length - start);
        text.Length = start;
        text.Append('[').Append(label).Append("](").Append(url).Append(')');
    }

    private void ReadRun(W.Run run, InlineState state)
    {
        if (!_options.IncludeHiddenText && IsHidden(run))
        {
            return;
        }

        foreach (var child in run.ChildElements)
        {
            switch (child)
            {
                case W.Text text:
                    state.Text.Append(text.Text);
                    break;

                case W.DeletedText deleted:
                    state.Text.Append(deleted.Text);
                    break;

                case W.TabChar or W.PositionalTab:
                    state.AppendSpace();
                    break;

                case W.Break lineBreak:
                    if (lineBreak.Type?.Value == W.BreakValues.Page || lineBreak.Type?.Value == W.BreakValues.Column)
                    {
                        state.AppendSpace();
                    }
                    else
                    {
                        state.Text.Append('\n');
                    }

                    break;

                case W.CarriageReturn:
                    state.Text.Append('\n');
                    break;

                case W.NoBreakHyphen:
                    state.Text.Append('-');
                    break;

                case W.CommentReference comment when _options.IncludeComments:
                    AppendCommentMarker(state, comment.Id?.Value);
                    break;

                case W.FootnoteReference footnote:
                    AppendNoteMarker(state, endnote: false, footnote.Id?.Value);
                    break;

                case W.EndnoteReference endnote:
                    AppendNoteMarker(state, endnote: true, endnote.Id?.Value);
                    break;

                case W.FieldChar fieldChar:
                    ReadFieldChar(fieldChar, state);
                    break;

                case W.FieldCode code:
                    if (_fields.Count > 0 && !_fields.Peek().InResult)
                    {
                        _fields.Peek().Code.Append(code.Text);
                    }

                    break;

                case W.Drawing or W.Picture or W.EmbeddedObject or AlternateContent:
                    CollectTextBoxes(child, state);
                    break;
            }
        }
    }

    private void ReadFieldChar(W.FieldChar fieldChar, InlineState state)
    {
        var type = fieldChar.FieldCharType?.Value;
        if (type == W.FieldCharValues.Begin)
        {
            _fields.Push(new FieldState(state.Text));
        }
        else if (type == W.FieldCharValues.Separate && _fields.Count > 0)
        {
            var field = _fields.Peek();
            field.InResult = true;
            field.ResultStart = state.Text.Length;
        }
        else if (type == W.FieldCharValues.End && _fields.Count > 0)
        {
            var field = _fields.Pop();
            if (!field.InResult || !ReferenceEquals(field.Owner, state.Text) || state.Text.Length <= field.ResultStart)
            {
                return;
            }

            if (_dropPageFields && IsPageNumberField(field.Code.ToString()))
            {
                state.Text.Length = field.ResultStart;
            }
            else if (ExternalHyperlinkTarget(field.Code.ToString()) is { } url)
            {
                WrapAsLink(state.Text, field.ResultStart, url);
            }
        }
    }

    private void CollectTextBoxes(OpenXmlElement element, InlineState state)
    {
        switch (element)
        {
            case AlternateContentFallback:
                // The VML copy of what the DrawingML choice already holds.
                return;

            case W.TextBoxContent box:
                var paragraphs = new List<string>();
                foreach (var paragraph in box.Elements<W.Paragraph>())
                {
                    var text = ReadParagraphText(paragraph, state.Part, out _);
                    if (text.Length > 0) paragraphs.Add(text);
                }

                if (paragraphs.Count > 0)
                {
                    state.TextBoxes.Add(string.Join("\n", paragraphs));
                }

                return;
        }

        foreach (var child in element.ChildElements)
        {
            CollectTextBoxes(child, state);
        }
    }

    private static bool IsHidden(W.Run run)
        => run.RunProperties?.Vanish is { } vanish && (vanish.Val is null || vanish.Val.Value);

    private static bool ShowsPlaceholder(W.SdtProperties? properties)
        => properties?.GetFirstChild<W.ShowingPlaceholder>() is not null;

    [GeneratedRegex("""^\s*HYPERLINK\s+(?:\\o\s+"[^"]*"\s+)?"(?<url>[^"]+)"\s*$""", RegexOptions.IgnoreCase)]
    private static partial Regex HyperlinkInstruction();

    // A HYPERLINK field with a \l switch points inside the document: its result is plain text.
    private static string? ExternalHyperlinkTarget(string? instruction)
    {
        if (string.IsNullOrWhiteSpace(instruction) || instruction.Contains("\\l", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var match = HyperlinkInstruction().Match(instruction);
        return match.Success ? match.Groups["url"].Value : null;
    }

    private sealed class InlineState(OpenXmlPart part)
    {
        public OpenXmlPart Part { get; } = part;
        public StringBuilder Text { get; } = new();
        public List<string> TextBoxes { get; } = [];

        public void AppendSpace()
        {
            if (Text.Length > 0 && !char.IsWhiteSpace(Text[^1]))
            {
                Text.Append(' ');
            }
        }
    }

    private sealed class FieldState(StringBuilder owner)
    {
        public StringBuilder Owner { get; } = owner;
        public StringBuilder Code { get; } = new();
        public bool InResult { get; set; }
        public int ResultStart { get; set; }
    }
}
