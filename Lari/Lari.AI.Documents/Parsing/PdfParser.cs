using UglyToad.PdfPig;
using Lari.AI.Core.Documents.Domain;
using Lari.AI.Core.Documents.Ports;
using System.Text;
using System.Text.RegularExpressions;
using UglyToad.PdfPig.Actions;
using UglyToad.PdfPig.AcroForms.Fields;
using UglyToad.PdfPig.Annotations;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Exceptions;
using UglyToad.PdfPig.Outline;

namespace Lari.AI.Documents;

/// <summary>
/// Parser for PDF files, built on PdfPig. Words are grouped into lines per page; a line becomes a heading when it is a bookmark of its page (at the level of the outline) or when its font
/// is clearly larger than the median of the document (1.3, 1.5 and 1.8 times for levels 3, 2 and 1). Links become <c>[text](url)</c>, filled form fields are appended, images become attachments and
/// image blocks, and the information dictionary and the page count become metadata. <see cref="PdfParseOptions"/> adds header and footer removal and annotation text.
/// </summary>
public partial class PdfParser : IDocumentParser
{
    private readonly PdfParseOptions _options;

    /// <summary>Creates the parser.</summary>
    /// <param name="options">Reader options; <see langword="null"/> keeps the defaults.</param>
    public PdfParser(PdfParseOptions? options = null) => _options = options ?? new PdfParseOptions();

    private const float HeadingL1Threshold = 1.8f;
    private const float HeadingL2Threshold = 1.5f;
    private const float HeadingL3Threshold = 1.3f;

    /// <inheritdoc/>
    /// <remarks>True for <c>.pdf</c>, compared case-insensitively.</remarks>
    public bool CanParse(string extension) => extension.Equals(".pdf", StringComparison.OrdinalIgnoreCase);

    /// <inheritdoc/>
    /// <remarks>The text is the Markdown rendering of the blocks of <see cref="ParseStructuredAsync"/>, with the page spans of the pages.</remarks>
    public async Task<DocumentContent> ParseAsync(Stream stream, string fileName, CancellationToken cancellationToken = default)
    {
        var model = await ParseStructuredAsync(stream, fileName, cancellationToken);
        return DocumentLocations.ToContent(model);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// A stream that cannot seek is first copied into memory asynchronously; the file is then read on a thread-pool thread, and cancellation is checked between pages.
    /// Pages and images past the limits of <see cref="PdfParseOptions"/> are left out and a paragraph says so. Each block carries its page and its character range in the rendered text.
    /// The metadata always has <c>pages</c>, the page count of the file.
    /// </remarks>
    public async Task<DocumentModel> ParseStructuredAsync(Stream stream, string fileName, CancellationToken cancellationToken = default)
    {
        if (!stream.CanSeek)
        {
            var buffered = new MemoryStream();
            await stream.CopyToAsync(buffered, cancellationToken);
            buffered.Position = 0;
            stream = buffered;
        }

        return await Task.Run(() => Read(stream, cancellationToken), cancellationToken);
    }

    private DocumentModel Read(Stream stream, CancellationToken cancellationToken)
    {
        using var pdfDocument = Open(stream);
        var blocks = new List<Block>();
        var attachments = new List<DocumentAttachment>();
        var allSegments = new List<TextSegmentInfo>();
        var pageSegments = new List<(int PageNumber, IReadOnlyList<TextSegmentInfo> Segments)>();
        var annotationNotes = new List<(int Page, string Text)>();

        var pageCount = pdfDocument.NumberOfPages;
        var pagesToRead = _options.MaxPages > 0 ? Math.Min(pageCount, _options.MaxPages) : pageCount;
        var images = new ImageBudget(_options.MaxImages, _options.MaxImageBytes);

        foreach (var page in pdfDocument.GetPages().Take(pagesToRead))
        {
            cancellationToken.ThrowIfCancellationRequested();

            var annotations = ReadAnnotations(page);
            var links = annotations
                .Where(a => a.Type == AnnotationType.Link && a.Action is UriAction)
                .Select(a => (a.Rectangle, ((UriAction)a.Action!).Uri))
                .Where(link => !string.IsNullOrWhiteSpace(link.Uri))
                .ToList();
            if (_options.IncludeAnnotations)
            {
                annotationNotes.AddRange(annotations
                    .Where(a => a.Type != AnnotationType.Link && a.Type != AnnotationType.Widget && a.Type != AnnotationType.Popup)
                    .Where(a => !string.IsNullOrWhiteSpace(a.Content))
                    .Select(a => (page.Number, a.Content!.Trim())));
            }

            var segments = ReadTextSegments(page, links);
            pageSegments.Add((page.Number, segments));
            allSegments.AddRange(segments);
            ExtractImages(page, attachments, images, cancellationToken);
        }

        var medianFontSize = ComputeMedianFontSize(allSegments);
        var pageLines = pageSegments
            .Select(page => (page.PageNumber, Lines: ClusterIntoLines(page.Segments.ToList())))
            .ToList();
        if (_options.RemoveRepeatedHeadersAndFooters)
        {
            RemoveRepeatedHeadersAndFooters(pageLines);
        }

        var bookmarks = ReadBookmarks(pdfDocument);
        foreach (var (pageNumber, lines) in pageLines)
        {
            ProcessLines(ReadColumnsInOrder(lines), blocks, medianFontSize, pageNumber, bookmarks);
        }

        AppendFormFields(pdfDocument, blocks);
        AppendAnnotations(annotationNotes, blocks);

        foreach (var attachment in attachments)
        {
            if (attachment.ContentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
            {
                blocks.Add(new ImageBlock(attachment.Name, attachment.ContentType, attachment.DataBase64));
            }
        }

        if (images.Truncated)
        {
            blocks.Add(new ParagraphBlock($"[Images truncated: only the first {attachments.Count} images of the PDF were kept.]"));
        }

        if (pagesToRead < pageCount)
        {
            blocks.Add(new ParagraphBlock($"[PDF truncated: only the first {pagesToRead} of {pageCount} pages are indexed.]"));
        }

        var metadata = new Dictionary<string, object> { ["pages"] = pageCount };
        AddInformation(pdfDocument.Information, metadata);
        return new DocumentModel(DocumentLocations.Annotate(blocks), attachments, metadata);
    }

    private static PdfDocument Open(Stream stream)
    {
        try
        {
            return PdfDocument.Open(stream);
        }
        catch (PdfDocumentEncryptedException exception)
        {
            throw new InvalidDataException("The PDF is protected by a password. Remove the password and upload it again.", exception);
        }
    }

    private static List<TextSegmentInfo> ReadTextSegments(Page page, List<(PdfRectangle Rectangle, string Uri)> links)
    {
        var segments = new List<TextSegmentInfo>();

        foreach (var word in page.GetWords())
        {
            if (string.IsNullOrWhiteSpace(word.Text) || word.Letters.Count == 0)
            {
                continue;
            }

            var fontSize = (float)word.Letters.Average(letter => letter.FontSize);
            var isBold = word.Letters.Any(letter =>
                letter.FontName?.Contains("Bold", StringComparison.OrdinalIgnoreCase) == true);

            // A word belongs to a link when its centre lies inside the rectangle of the link annotation.
            var centre = word.BoundingBox.Centroid;
            var link = links.FirstOrDefault(l =>
                centre.X >= l.Rectangle.Left && centre.X <= l.Rectangle.Right &&
                centre.Y >= l.Rectangle.Bottom && centre.Y <= l.Rectangle.Top).Uri;

            segments.Add(new TextSegmentInfo(
                word.Text,
                (float)word.BoundingBox.Left,
                (float)word.BoundingBox.Bottom,
                (float)word.BoundingBox.Width,
                fontSize,
                isBold,
                link));
        }

        return segments;
    }

    private static float ComputeMedianFontSize(List<TextSegmentInfo> segments)
    {
        if (segments.Count == 0) return 12f;

        var sizes = segments
            .Select(s => s.FontSize)
            .OrderBy(s => s)
            .ToArray();

        return sizes[sizes.Length / 2];
    }

    private static List<LineInfo> ClusterIntoLines(List<TextSegmentInfo> segments, float yTolerance = 3f)
    {
        if (segments.Count == 0) return [];

        // The y axis of a PDF page points up, so the top of the page has the largest y: sort descending to read the
        // page top to bottom, and left to right inside a line.
        var sorted = segments.OrderByDescending(s => s.Y).ThenBy(s => s.X).ToList();
        var lines = new List<LineInfo>();
        var currentSegs = new List<TextSegmentInfo> { sorted[0] };
        var currentY = sorted[0].Y;

        for (int i = 1; i < sorted.Count; i++)
        {
            if (Math.Abs(sorted[i].Y - currentY) <= yTolerance)
            {
                currentSegs.Add(sorted[i]);
            }
            else
            {
                lines.Add(new LineInfo(
                    currentY,
                    [.. currentSegs.OrderBy(s => s.X)],
                    currentSegs.Min(s => s.X),
                    currentSegs.Max(s => s.X + s.Width)));
                currentSegs = [sorted[i]];
                currentY = sorted[i].Y;
            }
        }

        if (currentSegs.Count > 0)
        {
            lines.Add(new LineInfo(
                currentY,
                [.. currentSegs.OrderBy(s => s.X)],
                currentSegs.Min(s => s.X),
                currentSegs.Max(s => s.X + s.Width)));
        }

        return lines;
    }

    // ---- columns ---------------------------------------------------------------------------------------------------

    private const int MinColumnLines = 4;

    /// <summary>
    /// The lines of a page in reading order. When the page has two columns of prose, each line is cut at the gutter and the
    /// left column is read before the right one, between the lines that run across the gutter. Other pages are unchanged.
    /// </summary>
    private static List<LineInfo> ReadColumnsInOrder(List<LineInfo> lines)
    {
        if (lines.Count < MinColumnLines || FindGutter(lines) is not { } gutter) return lines;

        var minX = lines.Min(line => line.MinX);
        var maxX = lines.Max(line => line.MaxX);
        var ordered = new List<LineInfo>();
        var right = new List<LineInfo>();
        var left = new List<LineInfo>();
        var rightParts = new List<LineInfo>();

        foreach (var line in lines)
        {
            if (Crosses(line, gutter))
            {
                ordered.AddRange(right);
                right.Clear();
                ordered.Add(line);
                continue;
            }

            var before = line.Segments.Where(s => s.X < gutter).ToList();
            var after = line.Segments.Where(s => s.X >= gutter).ToList();
            if (before.Count > 0)
            {
                var part = Line(line.Y, before);
                left.Add(part);
                ordered.Add(part);
            }

            if (after.Count > 0)
            {
                var part = Line(line.Y, after);
                rightParts.Add(part);
                right.Add(part);
            }
        }

        ordered.AddRange(right);

        // A table also has a gap that no line crosses, so both sides must read as prose.
        return IsProse(left, gutter - minX) && IsProse(rightParts, maxX - gutter) ? ordered : lines;
    }

    /// <summary>The position in the middle of the text that the fewest lines run across, when most lines do not.</summary>
    private static float? FindGutter(List<LineInfo> lines)
    {
        var minX = lines.Min(line => line.MinX);
        var width = lines.Max(line => line.MaxX) - minX;
        var fewest = int.MaxValue;
        var best = new List<float>();
        for (var x = minX + width * 0.3f; x <= minX + width * 0.7f; x += 2f)
        {
            var crossing = lines.Count(line => Crosses(line, x));
            if (crossing < fewest)
            {
                fewest = crossing;
                best.Clear();
            }

            if (crossing == fewest) best.Add(x);
        }

        return best.Count > 0 && fewest <= lines.Count / 2 ? best[best.Count / 2] : null;
    }

    // A line runs across a position when a word covers it, or when the space around it is no wider than a word space.
    private static bool Crosses(LineInfo line, float x)
    {
        for (var i = 0; i < line.Segments.Count; i++)
        {
            var word = line.Segments[i];
            if (word.X <= x && x <= word.X + word.Width) return true;
            if (i > 0 && line.Segments[i - 1].X < x && x < word.X) return !IsWide(line.Segments[i - 1], word);
        }

        return false;
    }

    private static bool IsWide(TextSegmentInfo previous, TextSegmentInfo next)
        => next.X - (previous.X + previous.Width) > Math.Max(previous.FontSize, next.FontSize);

    // Lines of a column of prose have several words, fill much of the column and have no wide gap inside them.
    private static bool IsProse(List<LineInfo> lines, float columnWidth)
    {
        var prose = lines.Count(line => line.Segments.Count >= 3
            && line.MaxX - line.MinX >= columnWidth * 0.5f
            && !line.Segments.Skip(1).Where((word, i) => IsWide(line.Segments[i], word)).Any());
        return prose >= MinColumnLines && prose * 2 >= lines.Count;
    }

    private static LineInfo Line(float y, List<TextSegmentInfo> segments)
        => new(y, segments, segments.Min(s => s.X), segments.Max(s => s.X + s.Width));

    private static void ProcessLines(
        List<LineInfo> lines, List<Block> blocks, float medianFontSize, int pageNumber, Dictionary<(int Page, string Title), int> bookmarks)
    {
        // The source page goes on every block of this page; the character range is added once the text is rendered.
        var location = new SourceSpan(pageNumber, 0, 0);
        if (lines.Count == 0) return;

        // The blocks come out in reading order: a table is found where it sits on the page (a run of at least three
        // lines with the same number of words in aligned columns, also when prose lines come directly before or after
        // it), and the text before and after it stays before and after it.
        for (int i = 0; i < lines.Count;)
        {
            var end = TableRunEnd(lines, i);
            if (end - i >= 3)
            {
                blocks.Add(BuildTable(lines.GetRange(i, end - i)) with { Location = location });
                i = end;
                continue;
            }

            AddTextLine(lines[i], blocks, medianFontSize, pageNumber, location, bookmarks);
            i++;
        }
    }

    /// <summary>
    /// The end (exclusive) of the longest run of lines that starts at <paramref name="start"/>, have the same number
    /// of words (two or more) and keep their words in aligned columns. A run shorter than three lines is not a table.
    /// </summary>
    private static int TableRunEnd(List<LineInfo> lines, int start)
    {
        var count = lines[start].Segments.Count;
        if (count < 2) return start + 1;

        var end = start + 1;
        while (end < lines.Count
            && lines[end].Segments.Count == count
            && ColumnsAligned(lines.GetRange(start, end - start + 1)))
        {
            end++;
        }

        return end;
    }

    private static void AddTextLine(
        LineInfo line, List<Block> blocks, float medianFontSize, int pageNumber, SourceSpan location,
        Dictionary<(int Page, string Title), int> bookmarks)
    {
        var text = JoinSegments(line.Segments);
        if (string.IsNullOrWhiteSpace(text)) return;

        var maxFontSize = line.Segments.Max(s => s.FontSize);
        var ratio = maxFontSize / medianFontSize;

        // A line that is a bookmark (outline entry) of its page is a heading of the level the outline gives it, whatever
        // its font size: many PDFs set headings in the body size.
        var plain = NormalizeTitle(string.Join(" ", line.Segments.Select(s => s.Text)));
        if (bookmarks.Remove((pageNumber, plain), out var bookmarkLevel))
        {
            blocks.Add(new HeadingBlock(Math.Clamp(bookmarkLevel, 1, 6), text) { Location = location });
        }
        else if (ratio >= HeadingL1Threshold)
        {
            blocks.Add(new HeadingBlock(1, text) { Location = location });
        }
        else if (ratio >= HeadingL2Threshold)
        {
            blocks.Add(new HeadingBlock(2, text) { Location = location });
        }
        else if (ratio >= HeadingL3Threshold)
        {
            blocks.Add(new HeadingBlock(3, text) { Location = location });
        }
        else
        {
            // A paragraph is only continued on the same page: text that runs over a page break starts a new
            // paragraph, so every block belongs to exactly one page.
            if (blocks.Count > 0 && blocks[^1] is ParagraphBlock lastPara && lastPara.Location?.Page == pageNumber)
            {
                blocks[^1] = lastPara with { Text = JoinLines(lastPara.Text, text) };
            }
            else
            {
                blocks.Add(new ParagraphBlock(text) { Location = location });
            }
        }
    }

    private static bool ColumnsAligned(List<LineInfo> lines)
    {
        var columnSets = lines.Select(line =>
            line.Segments.Select(s => s.X).OrderBy(x => x).ToList()).ToList();

        var colCount = columnSets[0].Count;
        for (int c = 0; c < colCount; c++)
        {
            var positions = columnSets.Select(cols => cols[c]).ToList();
            var avg = positions.Average();
            if (positions.Any(p => Math.Abs(p - avg) > 15f)) return false;
        }

        return true;
    }

    private static TableBlock BuildTable(List<LineInfo> lines)
    {
        var headers = lines[0].Segments.Select(CellText).ToList();
        var rows = new List<IReadOnlyList<string>>();
        for (int i = 1; i < lines.Count; i++)
        {
            rows.Add(lines[i].Segments.Select(CellText).ToList());
        }
        return new TableBlock(headers, rows);
    }

    private static string CellText(TextSegmentInfo segment)
        => segment.Link is { } uri ? $"[{segment.Text.Trim()}]({uri})" : segment.Text.Trim();

    /// <summary>The words of a line joined by spaces; consecutive words of one link become one <c>[text](uri)</c>.</summary>
    private static string JoinSegments(IReadOnlyList<TextSegmentInfo> segments)
    {
        var text = new StringBuilder();
        for (var i = 0; i < segments.Count;)
        {
            var link = segments[i].Link;
            var end = i + 1;
            while (link is not null && end < segments.Count && segments[end].Link == link) end++;

            if (text.Length > 0) text.Append(' ');
            var words = string.Join(" ", segments.Skip(i).Take(end - i).Select(s => s.Text));
            text.Append(link is null ? words : $"[{words}]({link})");
            i = end;
        }

        return text.ToString().Trim();
    }

    /// <summary>
    /// Joins a line to the paragraph before it. A word that was split with a hyphen at the end of the line is put back
    /// together ("hyphen-" + "ation" gives "hyphenation", also with a soft hyphen); the hyphen of a compound word is kept:
    /// it is only removed when it follows a lowercase letter and the next line starts in lowercase.
    /// </summary>
    internal static string JoinLines(string previous, string next)
    {
        if (previous.EndsWith('­'))
        {
            return previous[..^1] + next;
        }

        if (previous.Length >= 2 && previous[^1] == '-' && char.IsLower(previous[^2]) && next.Length > 0 && char.IsLower(next[0]))
        {
            return previous[..^1] + next;
        }

        return previous + " " + next;
    }

    private static string NormalizeTitle(string text)
        => string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToLowerInvariant();

    // ---- outline, form, annotations, repeated lines ----------------------------------------------------------------

    private static Dictionary<(int Page, string Title), int> ReadBookmarks(PdfDocument document)
    {
        var result = new Dictionary<(int, string), int>();
        try
        {
            if (document.TryGetBookmarks(out var bookmarks))
            {
                foreach (var node in bookmarks.GetNodes().OfType<DocumentBookmarkNode>())
                {
                    var title = NormalizeTitle(node.Title ?? "");
                    if (title.Length > 0) result.TryAdd((node.PageNumber, title), node.Level + 1);
                }
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // A damaged outline is not worth failing the text for.
            result.Clear();
        }

        return result;
    }

    private static IReadOnlyList<Annotation> ReadAnnotations(Page page)
    {
        try
        {
            return page.GetAnnotations().ToList();
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return [];
        }
    }

    private static void AppendFormFields(PdfDocument document, List<Block> blocks)
    {
        var items = new List<string>();
        try
        {
            if (!document.TryGetForm(out var form)) return;

            foreach (var field in form.Fields)
            {
                var name = field.Information.AlternateName is { Length: > 0 } alternate ? alternate : field.Information.PartialName;
                var value = field switch
                {
                    AcroTextField text => text.Value,
                    AcroCheckboxField checkbox => checkbox.IsChecked ? "checked" : null,
                    AcroRadioButtonField radio => radio.IsSelected ? radio.CurrentValue?.Data : null,
                    AcroComboBoxField combo => string.Join(", ", combo.SelectedOptions),
                    AcroListBoxField list => string.Join(", ", list.SelectedOptions),
                    _ => null
                };
                if (!string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(value))
                {
                    items.Add($"{name.Trim()}: {value.Trim()}");
                }
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // An unreadable form is skipped; the page text is already read.
        }

        if (items.Count > 0)
        {
            // The values of a form are not drawn in the page content, so the page text does not hold them.
            blocks.Add(new HeadingBlock(1, "Form fields"));
            blocks.Add(new ListBlock(false, items));
        }
    }

    private static void AppendAnnotations(List<(int Page, string Text)> notes, List<Block> blocks)
    {
        if (notes.Count == 0) return;

        blocks.Add(new HeadingBlock(1, "Annotations"));
        blocks.Add(new ListBlock(false, notes.Select(note => $"Page {note.Page}: {note.Text.Replace('\r', ' ').Replace('\n', ' ')}").ToList()));
    }

    private static void AddInformation(DocumentInformation information, Dictionary<string, object> metadata)
    {
        void Add(string key, string? value)
        {
            if (!string.IsNullOrWhiteSpace(value)) metadata[key] = value.Trim();
        }

        Add("title", information.Title);
        Add("author", information.Author);
        Add("subject", information.Subject);
        Add("keywords", information.Keywords);
        Add("creator", information.Creator);
        Add("producer", information.Producer);
        Add("created", ParsePdfDate(information.CreationDate));
        Add("modified", ParsePdfDate(information.ModifiedDate));
    }

    // "D:20260502101500+01'00'" -> "2026-05-02T10:15:00"; the zone, when the file has one, is not applied.
    [GeneratedRegex(@"^D?:?(?<y>\d{4})(?<m>\d{2})?(?<d>\d{2})?(?<h>\d{2})?(?<n>\d{2})?(?<s>\d{2})?")]
    private static partial Regex PdfDate();

    private static string? ParsePdfDate(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var match = PdfDate().Match(value.Trim());
        if (!match.Success) return value.Trim();

        string Part(string name, string fallback) => match.Groups[name].Success ? match.Groups[name].Value : fallback;
        var date = $"{match.Groups["y"].Value}-{Part("m", "01")}-{Part("d", "01")}";
        return match.Groups["h"].Success ? $"{date}T{Part("h", "00")}:{Part("n", "00")}:{Part("s", "00")}" : date;
    }

    /// <summary>
    /// Removes the lines that repeat at the top or bottom of most pages. A line is compared with its digits replaced, so
    /// "Page 3 of 12" and "Page 4 of 12" are the same line. Only the first two and the last two lines of a page are
    /// candidates, and only documents of at least three pages are touched.
    /// </summary>
    private static void RemoveRepeatedHeadersAndFooters(List<(int PageNumber, List<LineInfo> Lines)> pages)
    {
        if (pages.Count < 3) return;

        static IEnumerable<LineInfo> Edges(List<LineInfo> lines)
            => lines.Take(2).Concat(lines.Skip(Math.Max(2, lines.Count - 2)));

        var seenOnPages = new Dictionary<string, int>();
        foreach (var (_, lines) in pages)
        {
            foreach (var key in Edges(lines).Select(RepeatKey).Where(k => k.Length > 0).Distinct())
            {
                seenOnPages[key] = seenOnPages.GetValueOrDefault(key) + 1;
            }
        }

        var threshold = Math.Max(3, (int)Math.Ceiling(pages.Count * 0.6));
        var repeated = seenOnPages.Where(pair => pair.Value >= threshold).Select(pair => pair.Key).ToHashSet();
        if (repeated.Count == 0) return;

        for (var i = 0; i < pages.Count; i++)
        {
            var edges = Edges(pages[i].Lines).ToHashSet();
            pages[i] = (pages[i].PageNumber, pages[i].Lines.Where(line => !(edges.Contains(line) && repeated.Contains(RepeatKey(line)))).ToList());
        }
    }

    private static string RepeatKey(LineInfo line)
        => string.Join(' ', DigitRun().Replace(string.Join(" ", line.Segments.Select(s => s.Text)), "#")
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToLowerInvariant();

    [GeneratedRegex(@"\d+")]
    private static partial Regex DigitRun();

    private static void ExtractImages(Page page, List<DocumentAttachment> attachments, ImageBudget budget, CancellationToken cancellationToken)
    {
        if (budget.Truncated) return;

        var imageIndex = 0;
        foreach (var image in page.GetImages())
        {
            cancellationToken.ThrowIfCancellationRequested();

            // Decoding an image allocates its pixels, so the limits are checked before and after it.
            if (budget.IsFull || budget.IsTooLargeToDecode((long)image.WidthInSamples * image.HeightInSamples))
            {
                budget.Truncated = true;
                return;
            }

            if (!TryGetImageBytes(image, out var bytes, out var contentType, out var extension))
            {
                continue;
            }

            if (!budget.TryTake(bytes.Length))
            {
                budget.Truncated = true;
                return;
            }

            var imgName = $"page_{page.Number}_{imageIndex++}.{extension}";
            attachments.Add(new DocumentAttachment(imgName, contentType,
                Convert.ToBase64String(bytes)));
        }
    }

    private static bool TryGetImageBytes(
        IPdfImage image,
        out byte[] bytes,
        out string contentType,
        out string extension)
    {
        if (image.TryGetPng(out var pngBytes) && pngBytes.Length > 0)
        {
            bytes = pngBytes;
            contentType = "image/png";
            extension = "png";
            return true;
        }

        var rawBytes = image.RawBytes.ToArray();
        if (StartsWith(rawBytes, 0xFF, 0xD8, 0xFF))
        {
            bytes = rawBytes;
            contentType = "image/jpeg";
            extension = "jpg";
            return true;
        }

        if (StartsWith(rawBytes, 0x00, 0x00, 0x00, 0x0C, 0x6A, 0x50, 0x20, 0x20))
        {
            bytes = rawBytes;
            contentType = "image/jp2";
            extension = "jp2";
            return true;
        }

        bytes = [];
        contentType = string.Empty;
        extension = string.Empty;
        return false;
    }

    private static bool StartsWith(byte[] bytes, params byte[] prefix)
        => bytes.Length >= prefix.Length && bytes.AsSpan(0, prefix.Length).SequenceEqual(prefix);

    /// <summary>What is left of the image limits of one document.</summary>
    private sealed class ImageBudget(int maxImages, long maxBytes)
    {
        private int _images;
        private long _bytes;

        public bool Truncated { get; set; }

        public bool IsFull => maxImages > 0 && _images >= maxImages;

        public bool IsTooLargeToDecode(long pixels) => maxBytes > 0 && pixels > maxBytes;

        public bool TryTake(long bytes)
        {
            if (maxBytes > 0 && _bytes + bytes > maxBytes) return false;
            _bytes += bytes;
            _images++;
            return true;
        }
    }

    private readonly record struct TextSegmentInfo(string Text, float X, float Y, float Width, float FontSize, bool IsBold, string? Link = null);

    private readonly record struct LineInfo(float Y, IReadOnlyList<TextSegmentInfo> Segments, float MinX, float MaxX);

}
