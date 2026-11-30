using ExcelDataReader;
using Lari.AI.Core.Documents.Domain;
using Lari.AI.Core.Documents.Ports;
using Lari.AI.Documents.Security;
using System.Text;

namespace Lari.AI.Documents;

/// <summary>
/// Parser for Excel workbooks (<c>.xlsx</c> and <c>.xls</c>). Each visible, non-empty worksheet becomes a level 2 heading with its name followed by a table whose first row is the header;
/// <c>.xlsx</c> workbooks also add chart descriptions, cell comments (when <see cref="ExcelParseOptions.IncludeComments"/> is set) and a table of the named ranges at the end.
/// The page of a block is the 1-based position of its worksheet in the workbook.
/// </summary>
public class ExcelParser : IDocumentParser
{
    private readonly ExcelParseOptions _options;

    static ExcelParser() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    /// <summary>Creates the parser.</summary>
    /// <param name="options">Reader options; <see langword="null"/> keeps the defaults (hidden sheets and comments are not read).</param>
    public ExcelParser(ExcelParseOptions? options = null) => _options = options ?? new ExcelParseOptions();

    /// <inheritdoc/>
    /// <remarks>True for <c>.xlsx</c> and <c>.xls</c>, compared case-insensitively.</remarks>
    public bool CanParse(string extension) => extension.Equals(".xlsx", StringComparison.OrdinalIgnoreCase) || extension.Equals(".xls", StringComparison.OrdinalIgnoreCase);

    /// <inheritdoc/>
    /// <remarks>The text is the Markdown rendering of the blocks of <see cref="ParseStructuredAsync"/>.</remarks>
    public async Task<DocumentContent> ParseAsync(Stream stream, string fileName, CancellationToken cancellationToken = default)
    {
        var model = await ParseStructuredAsync(stream, fileName, cancellationToken);
        return DocumentLocations.ToContent(model);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// A stream that cannot seek is copied into memory first. Content that starts with a ZIP signature is checked by <see cref="Lari.AI.Documents.Security.ZipBombGuard"/> whatever the file name is
    /// (<see cref="InvalidDataException"/> when a limit is exceeded). Worksheets with no rows are skipped, and hidden ones unless <see cref="ExcelParseOptions.IncludeHiddenSheets"/> is set;
    /// cell values are rendered by <see cref="ExcelValueFormatter"/>.
    /// </remarks>
    public async Task<DocumentModel> ParseStructuredAsync(Stream stream, string fileName, CancellationToken cancellationToken = default)
    {
        // The guard is selected by content, not by file name: a ZIP archive
        // renamed to any extension is still inspected before it is parsed.
        // Non-seekable input is buffered first so that the signature can be
        // inspected and the stream rewound.
        if (!stream.CanSeek)
        {
            var buffered = new MemoryStream();
            await stream.CopyToAsync(buffered, cancellationToken);
            buffered.Position = 0;
            stream = buffered;
        }

        ZipBombGuard.ValidateIfZipArchive(stream);

        var sheets = ReadSheets(stream, cancellationToken);
        var supplement = IsZipPackage(stream)
            ? XlsxSupplement.Load(stream, _options.IncludeComments, cancellationToken)
            : XlsxSupplement.Empty;

        var blocks = new List<Block>();
        foreach (var sheet in sheets)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var rows = sheet.DisplayRows();
            if (rows.Count == 0 || (sheet.Hidden && !_options.IncludeHiddenSheets)) continue;

            // The page of a sheet is its 1-based position in the workbook, so an empty or hidden sheet does not shift the numbers.
            var location = new SourceSpan(sheet.Number, 0, 0);
            blocks.Add(new HeadingBlock(2, sheet.Name) { Location = location });
            blocks.Add(new TableBlock(rows[0], rows.Skip(1).Select(row => (IReadOnlyList<string>)row).ToList()) { Location = location });

            var extras = supplement.ForSheet(sheet.Name);
            foreach (var chart in extras.Charts)
            {
                blocks.Add(new ParagraphBlock(DescribeChart(chart)) { Location = location });
            }

            if (extras.Comments.Count > 0)
            {
                blocks.Add(new ParagraphBlock("Cell comments:") { Location = location });
                blocks.Add(new ListBlock(false, extras.Comments.Select(c => DescribeComment(c, sheet, rows[0])).ToList()) { Location = location });
            }
        }

        if (supplement.DefinedNames.Count > 0)
        {
            // Names belong to the workbook, not to one sheet: no page, so the chunk does not claim one.
            blocks.Add(new HeadingBlock(2, "Named ranges"));
            blocks.Add(new TableBlock(
                ["Name", "Refers to", "Scope"],
                supplement.DefinedNames.Select(n => (IReadOnlyList<string>)[Escape(n.Name), Escape(n.RefersTo), Escape(n.Scope)]).ToList()));
        }

        return new DocumentModel(
            DocumentLocations.Annotate(blocks),
            supplement.Images.Count == 0 ? null : supplement.Images,
            supplement.Properties.Count == 0 ? null : supplement.Properties);
    }

    // ---- cells --------------------------------------------------------------------------------------------------

    private static List<SheetGrid> ReadSheets(Stream stream, CancellationToken cancellationToken)
    {
        stream.Position = 0;
        using var reader = ExcelReaderFactory.CreateReader(stream, new ExcelReaderConfiguration { LeaveOpen = true });
        var sheets = new List<SheetGrid>();
        var number = 0;

        do
        {
            cancellationToken.ThrowIfCancellationRequested();
            number++;

            var rows = new List<string[]>();
            while (reader.Read())
            {
                var cells = new string[reader.FieldCount];
                for (var i = 0; i < cells.Length; i++)
                {
                    var value = reader.GetValue(i);
                    cells[i] = Escape(ExcelValueFormatter.Format(value, value is double or DateTime ? reader.GetNumberFormatString(i) : null));
                }

                rows.Add(cells);
            }

            var hidden = !string.Equals(reader.VisibleState, "visible", StringComparison.OrdinalIgnoreCase);
            var sheet = new SheetGrid(number, reader.Name, hidden, rows);
            sheet.ApplyMerges(reader.MergeCells);
            sheets.Add(sheet);
        }
        while (reader.NextResult());

        return sheets;
    }

    private static string Escape(string text)
        => text.Replace("\r\n", " ").Replace("\n", " ").Replace("\r", " ").Replace("|", "\\|").Trim();

    private static bool IsZipPackage(Stream stream)
    {
        stream.Position = 0;
        var signature = new byte[2];
        var read = stream.Read(signature, 0, 2);
        stream.Position = 0;
        return read == 2 && signature[0] == (byte)'P' && signature[1] == (byte)'K';
    }

    private static string DescribeChart(XlsxSupplement.ChartInfo chart)
    {
        var text = new StringBuilder("[Chart]");
        if (!string.IsNullOrWhiteSpace(chart.Title)) text.Append(' ').Append(chart.Title);
        if (chart.Series.Count > 0) text.Append(" - series: ").AppendJoin(", ", chart.Series);
        if (chart.AxisTitles.Count > 0) text.Append(" - axes: ").AppendJoin(", ", chart.AxisTitles);
        return text.ToString();
    }

    private static string DescribeComment(XlsxSupplement.CellComment comment, SheetGrid sheet, IReadOnlyList<string> header)
    {
        var (row, column) = ParseCellReference(comment.Cell);
        var value = sheet.ValueAt(row, column);
        var title = column >= 0 && column < header.Count ? header[column] : "";
        var context = (title.Length, value.Length) switch
        {
            (0, 0) => "",
            (0, _) => $" (= {value})",
            (_, 0) => $" ({title})",
            _ => $" ({title} = {value})"
        };
        return $"{comment.Cell}{context}: {Escape(comment.Text)}{(comment.Author is null ? "" : $" ({Escape(comment.Author)})")}";
    }

    // "B3" -> (row 2, column 1), both zero-based; (-1, -1) when the reference is not an A1 reference.
    private static (int Row, int Column) ParseCellReference(string reference)
    {
        var column = 0;
        var i = 0;
        for (; i < reference.Length && char.IsAsciiLetter(reference[i]); i++)
        {
            column = column * 26 + (char.ToUpperInvariant(reference[i]) - 'A' + 1);
        }

        return i > 0 && i < reference.Length && int.TryParse(reference.AsSpan(i), out var rowNumber) && rowNumber > 0
            ? (rowNumber - 1, column - 1)
            : (-1, -1);
    }

    private sealed class SheetGrid(int number, string name, bool hidden, List<string[]> rows)
    {
        public int Number { get; } = number;
        public string Name { get; } = name;
        public bool Hidden { get; } = hidden;

        public string ValueAt(int row, int column)
            => row >= 0 && row < rows.Count && column >= 0 && column < rows[row].Length ? rows[row][column] : "";

        /// <summary>
        /// A merged range holds its value in the top-left cell only. The value is repeated down the first column of the
        /// range, so every row line stands on its own; the other columns of the range stay empty, as a banner spanning
        /// several columns is one value, not one per column.
        /// </summary>
        public void ApplyMerges(CellRange[]? merges)
        {
            foreach (var range in merges ?? [])
            {
                var value = ValueAt(range.FromRow, range.FromColumn);
                for (var row = range.FromRow; row <= range.ToRow; row++)
                {
                    for (var column = range.FromColumn; column <= range.ToColumn; column++)
                    {
                        if (row >= rows.Count || column >= rows[row].Length || (row == range.FromRow && column == range.FromColumn)) continue;
                        rows[row][column] = column == range.FromColumn ? value : "";
                    }
                }
            }
        }

        /// <summary>The rows to show: without the blank rows, and without the columns that are empty in every row.</summary>
        public List<string[]> DisplayRows()
        {
            var kept = rows.Where(row => row.Any(cell => cell.Length > 0)).ToList();
            if (kept.Count == 0) return [];

            var width = kept.Max(row => Array.FindLastIndex(row, cell => cell.Length > 0) + 1);
            return kept.Select(row => row.Length >= width
                ? row[..width]
                : [.. row, .. Enumerable.Repeat("", width - row.Length)]).ToList();
        }
    }
}
