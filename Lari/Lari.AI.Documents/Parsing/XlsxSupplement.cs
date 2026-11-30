using DocumentFormat.OpenXml.Packaging;
using Lari.AI.Core.Documents.Domain;
using A = DocumentFormat.OpenXml.Drawing;
using C = DocumentFormat.OpenXml.Drawing.Charts;
using S = DocumentFormat.OpenXml.Spreadsheet;

namespace Lari.AI.Documents;

/// <summary>
/// What an <c>.xlsx</c> package holds beyond the cell grid that ExcelDataReader reads: cell comments, chart titles and
/// series names, embedded images, defined names and the document properties. It is best effort: a package that the Open
/// XML reader cannot open gives an empty supplement and the cell grid is still read.
/// </summary>
internal sealed class XlsxSupplement
{
    public static readonly XlsxSupplement Empty = new();

    private readonly Dictionary<string, SheetExtras> _sheets = new(StringComparer.Ordinal);

    public List<DefinedNameInfo> DefinedNames { get; } = [];
    public List<DocumentAttachment> Images { get; } = [];
    public Dictionary<string, object> Properties { get; } = [];

    public SheetExtras ForSheet(string name) => _sheets.TryGetValue(name, out var extras) ? extras : SheetExtras.None;

    public static XlsxSupplement Load(Stream stream, bool readComments, CancellationToken cancellationToken)
    {
        var supplement = new XlsxSupplement();
        try
        {
            stream.Position = 0;
            using var document = SpreadsheetDocument.Open(stream, false);
            supplement.ReadProperties(document);
            if (document.WorkbookPart is { } workbook)
            {
                supplement.ReadWorkbook(workbook, readComments, cancellationToken);
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // A workbook that only the lenient cell reader understands: the cells are enough.
            return new XlsxSupplement();
        }

        return supplement;
    }

    private void ReadProperties(SpreadsheetDocument document)
    {
        var properties = document.PackageProperties;
        void Add(string key, string? value)
        {
            if (!string.IsNullOrWhiteSpace(value)) Properties[key] = value.Trim();
        }

        Add("title", properties.Title);
        Add("author", properties.Creator);
        Add("subject", properties.Subject);
        Add("keywords", properties.Keywords);
        Add("description", properties.Description);
        Add("lastModifiedBy", properties.LastModifiedBy);
        Add("category", properties.Category);
        Add("created", properties.Created?.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture));
        Add("modified", properties.Modified?.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture));
    }

    private void ReadWorkbook(WorkbookPart workbook, bool readComments, CancellationToken cancellationToken)
    {
        var sheetNames = workbook.Workbook?.Sheets?.Elements<S.Sheet>().Select(s => s.Name?.Value ?? "").ToList() ?? [];
        var seenImages = new HashSet<string>(StringComparer.Ordinal);

        foreach (var sheet in workbook.Workbook?.Sheets?.Elements<S.Sheet>() ?? [])
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (sheet.Name?.Value is not { } name || sheet.Id?.Value is not { } relationshipId) continue;
            if (workbook.GetPartById(relationshipId) is not WorksheetPart worksheet) continue;

            var comments = readComments ? ReadComments(worksheet) : [];
            var charts = new List<ChartInfo>();
            if (worksheet.DrawingsPart is { } drawings)
            {
                charts.AddRange(drawings.ChartParts.Select(ReadChart).OfType<ChartInfo>());
                foreach (var image in drawings.ImageParts)
                {
                    var key = image.Uri.ToString();
                    if (!seenImages.Add(key)) continue;

                    using var imageStream = image.GetStream();
                    using var buffer = new MemoryStream();
                    imageStream.CopyTo(buffer);
                    Images.Add(new DocumentAttachment(Path.GetFileName(key), image.ContentType, Convert.ToBase64String(buffer.ToArray())));
                }
            }

            _sheets[name] = new SheetExtras(comments, charts);
        }

        foreach (var defined in workbook.Workbook?.DefinedNames?.Elements<S.DefinedName>() ?? [])
        {
            var name = defined.Name?.Value;
            var formula = defined.Text?.Trim();
            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(formula)) continue;
            if (name.StartsWith("_xlnm.", StringComparison.OrdinalIgnoreCase) || name.StartsWith("_xlfn", StringComparison.OrdinalIgnoreCase)) continue;
            if (defined.Hidden?.Value == true) continue;

            var scope = defined.LocalSheetId?.Value is { } index && index < sheetNames.Count ? sheetNames[(int)index] : "workbook";
            DefinedNames.Add(new DefinedNameInfo(name, formula, scope));
        }
    }

    private static List<CellComment> ReadComments(WorksheetPart worksheet)
    {
        var result = new List<CellComment>();
        if (worksheet.WorksheetCommentsPart?.Comments is not { } comments) return result;

        var authors = comments.Authors?.Elements<S.Author>().Select(a => a.Text).ToList() ?? [];
        foreach (var comment in comments.CommentList?.Elements<S.Comment>() ?? [])
        {
            var cell = comment.Reference?.Value;
            var text = comment.CommentText?.InnerText;
            if (string.IsNullOrWhiteSpace(cell) || string.IsNullOrWhiteSpace(text)) continue;

            var author = comment.AuthorId?.Value is { } id && id < authors.Count ? authors[(int)id] : null;
            // A threaded comment is stored twice: the thread, and a legacy note whose text is a notice for old versions of
            // Excel followed by the comment ("Comment:") and whose author is a "tc=" thread id.
            var marker = "Comment:";
            if (text.StartsWith("[Threaded comment]", StringComparison.Ordinal) && text.Contains(marker, StringComparison.Ordinal))
            {
                text = text[(text.IndexOf(marker, StringComparison.Ordinal) + marker.Length)..];
            }

            if (author is not null && (author.StartsWith("tc=", StringComparison.Ordinal) || string.IsNullOrWhiteSpace(author))) author = null;
            result.Add(new CellComment(cell, author?.Trim(), text.Trim()));
        }

        return result;
    }

    private static ChartInfo? ReadChart(ChartPart part)
    {
        var chart = part.ChartSpace?.GetFirstChild<C.Chart>();
        if (chart is null) return null;

        var title = chart.GetFirstChild<C.Title>() is { } titleElement ? TitleText(titleElement) : null;
        var series = chart.Descendants<C.SeriesText>()
            .Select(s => string.Concat(s.Descendants<C.NumericValue>().Select(v => v.Text)))
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Distinct()
            .ToList();
        var axes = chart.PlotArea?.Descendants<C.Title>().Select(TitleText).Where(t => !string.IsNullOrWhiteSpace(t)).Cast<string>().ToList() ?? [];
        return string.IsNullOrWhiteSpace(title) && series.Count == 0 && axes.Count == 0 ? null : new ChartInfo(title, series, axes);
    }

    private static string? TitleText(C.Title title)
    {
        var text = string.Concat(title.Descendants<A.Text>().Select(t => t.Text));
        if (string.IsNullOrWhiteSpace(text))
        {
            // A title that points at a cell keeps the cell's text in the cache.
            text = string.Concat(title.Descendants<C.NumericValue>().Select(v => v.Text));
        }

        return string.IsNullOrWhiteSpace(text) ? null : text.Trim();
    }

    internal sealed record SheetExtras(IReadOnlyList<CellComment> Comments, IReadOnlyList<ChartInfo> Charts)
    {
        public static readonly SheetExtras None = new([], []);
    }

    internal sealed record CellComment(string Cell, string? Author, string Text);

    internal sealed record ChartInfo(string? Title, IReadOnlyList<string> Series, IReadOnlyList<string> AxisTitles);

    internal sealed record DefinedNameInfo(string Name, string RefersTo, string Scope);
}
