using System.IO.Compression;
using System.Text;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using Sx = DocumentFormat.OpenXml.Spreadsheet;
using DocumentFormat.OpenXml.Wordprocessing;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;

namespace Lari.Samples.Common;

/// <summary>One block of a generated Word document.</summary>
/// <param name="Kind"><c>heading</c>, <c>paragraph</c> or <c>table</c>.</param>
/// <param name="Text">The heading or paragraph text (ignored for a table).</param>
/// <param name="Rows">The rows of a table, the first row being the header.</param>
public sealed record DocxBlock(string Kind, string Text = "", IReadOnlyList<IReadOnlyList<string>>? Rows = null)
{
    /// <summary>A level-1 heading.</summary>
    public static DocxBlock Heading(string text) => new("heading", text);

    /// <summary>A paragraph.</summary>
    public static DocxBlock Paragraph(string text) => new("paragraph", text);

    /// <summary>A table; the first row is the header.</summary>
    public static DocxBlock Table(params string[][] rows) => new("table", Rows: rows.Select(row => (IReadOnlyList<string>)row).ToList());
}

/// <summary>
/// Builds small synthetic Word, PDF, Excel and PNG files, so an example can ship real binary documents (generated once and
/// committed under its <c>data</c> folder) or build one at test time, with no document tool installed. The files are valid
/// for the library's parsers; they are not designed to look like real documents.
/// </summary>
public static class SampleDocumentFactory
{
    /// <summary>A <c>.docx</c> with the given blocks and, when <paramref name="images"/> is given, each PNG embedded after the text.</summary>
    public static byte[] Docx(IEnumerable<DocxBlock> blocks, IEnumerable<byte[]>? images = null)
    {
        ArgumentNullException.ThrowIfNull(blocks);
        using var stream = new MemoryStream();
        using (var document = WordprocessingDocument.Create(stream, WordprocessingDocumentType.Document))
        {
            var main = document.AddMainDocumentPart();
            var body = new Body();
            foreach (var block in blocks)
            {
                switch (block.Kind)
                {
                    case "heading":
                        body.Append(new DocumentFormat.OpenXml.Wordprocessing.Paragraph(
                            new ParagraphProperties(new ParagraphStyleId { Val = "Heading1" }),
                            new Run(new Text(block.Text) { Space = SpaceProcessingModeValues.Preserve })));
                        break;
                    case "table":
                        body.Append(BuildTable(block.Rows ?? []));
                        break;
                    default:
                        body.Append(new DocumentFormat.OpenXml.Wordprocessing.Paragraph(
                            new Run(new Text(block.Text) { Space = SpaceProcessingModeValues.Preserve })));
                        break;
                }
            }

            main.Document = new DocumentFormat.OpenXml.Wordprocessing.Document(body);
            foreach (var image in images ?? [])
            {
                var part = main.AddImagePart(ImagePartType.Png);
                using var pixels = new MemoryStream(image);
                part.FeedData(pixels);
            }

            main.Document.Save();
        }

        return stream.ToArray();
    }

    /// <summary>A text <c>.pdf</c> with one page per entry of <paramref name="pages"/>. A line starting with <c># </c> is drawn larger, as a heading; a blank line separates paragraphs.</summary>
    public static byte[] Pdf(IEnumerable<IReadOnlyList<string>> pages)
    {
        ArgumentNullException.ThrowIfNull(pages);
        var builder = new PdfDocumentBuilder();
        var regular = builder.AddStandard14Font(Standard14Font.Helvetica);
        foreach (var lines in pages)
        {
            var page = builder.AddPage(595, 842);
            var y = 790.0;
            foreach (var line in lines)
            {
                if (line.Length == 0)
                {
                    y -= 14;
                    continue;
                }

                var heading = line.StartsWith("# ", StringComparison.Ordinal);
                var size = heading ? 22 : 11;
                page.AddText(heading ? line[2..] : line, size, new PdfPoint(50, y), regular);
                y -= heading ? 32 : 16;
            }
        }

        return builder.Build();
    }

    /// <summary>An <c>.xlsx</c> with one worksheet per entry; the first row of each sheet is its header row.</summary>
    public static byte[] Xlsx(IEnumerable<(string Name, IReadOnlyList<IReadOnlyList<string>> Rows)> sheets)
    {
        ArgumentNullException.ThrowIfNull(sheets);
        using var stream = new MemoryStream();
        using (var document = SpreadsheetDocument.Create(stream, SpreadsheetDocumentType.Workbook))
        {
            var workbook = document.AddWorkbookPart();
            workbook.Workbook = new Sx.Workbook();
            var sheetList = workbook.Workbook.AppendChild(new Sx.Sheets());
            uint id = 1;
            foreach (var (name, rows) in sheets)
            {
                var worksheet = workbook.AddNewPart<WorksheetPart>();
                var data = new Sx.SheetData();
                foreach (var row in rows)
                {
                    var xmlRow = new Sx.Row();
                    foreach (var cell in row)
                    {
                        xmlRow.Append(new Sx.Cell(new Sx.InlineString(new Sx.Text(cell)))
                        {
                            DataType = Sx.CellValues.InlineString
                        });
                    }

                    data.Append(xmlRow);
                }

                worksheet.Worksheet = new Sx.Worksheet(data);
                sheetList.Append(new Sx.Sheet { Id = workbook.GetIdOfPart(worksheet), SheetId = id++, Name = name });
            }

            workbook.Workbook.Save();
        }

        return stream.ToArray();
    }

    /// <summary>
    /// A small grayscale PNG that draws a table grid; <paramref name="seed"/> changes the shading of the header band, so two
    /// seeds give two different images (and two different SHA-256 values for <see cref="FakeOcrService"/>). It contains no text.
    /// </summary>
    public static byte[] Png(string seed, int width = 160, int height = 96)
    {
        ArgumentException.ThrowIfNullOrEmpty(seed);
        var shade = (byte)(200 + (Math.Abs(seed.Aggregate(17, (sum, character) => (sum * 31) + character)) % 40));
        var raw = new byte[(width + 1) * height];
        for (var y = 0; y < height; y++)
        {
            var row = y * (width + 1);
            raw[row] = 0; // filter type: none
            for (var x = 0; x < width; x++)
            {
                var line = y % 24 == 0 || x % 40 == 0 || y == height - 1 || x == width - 1;
                raw[row + 1 + x] = line ? (byte)30 : y < 24 ? shade : (byte)255;
            }
        }

        using var compressed = new MemoryStream();
        using (var zlib = new ZLibStream(compressed, CompressionLevel.Optimal, leaveOpen: true))
        {
            zlib.Write(raw);
        }

        using var png = new MemoryStream();
        png.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        var header = new byte[13];
        WriteInt(header, 0, width);
        WriteInt(header, 4, height);
        header[8] = 8; // bit depth
        header[9] = 0; // grayscale
        WriteChunk(png, "IHDR", header);
        WriteChunk(png, "IDAT", compressed.ToArray());
        WriteChunk(png, "IEND", []);
        return png.ToArray();
    }

    private static DocumentFormat.OpenXml.Wordprocessing.Table BuildTable(IReadOnlyList<IReadOnlyList<string>> rows)
    {
        var table = new DocumentFormat.OpenXml.Wordprocessing.Table(new TableProperties(
            new TableBorders(
                new TopBorder { Val = BorderValues.Single, Size = 4 },
                new BottomBorder { Val = BorderValues.Single, Size = 4 },
                new InsideHorizontalBorder { Val = BorderValues.Single, Size = 4 },
                new InsideVerticalBorder { Val = BorderValues.Single, Size = 4 })));
        foreach (var cells in rows)
        {
            var row = new TableRow();
            foreach (var cell in cells)
            {
                row.Append(new TableCell(new DocumentFormat.OpenXml.Wordprocessing.Paragraph(
                    new Run(new Text(cell) { Space = SpaceProcessingModeValues.Preserve }))));
            }

            table.Append(row);
        }

        return table;
    }

    private static void WriteChunk(Stream stream, string type, byte[] data)
    {
        var length = new byte[4];
        WriteInt(length, 0, data.Length);
        stream.Write(length);
        var typeBytes = Encoding.ASCII.GetBytes(type);
        stream.Write(typeBytes);
        stream.Write(data);
        var crc = Crc32(typeBytes, data);
        var crcBytes = new byte[4];
        WriteInt(crcBytes, 0, unchecked((int)crc));
        stream.Write(crcBytes);
    }

    private static void WriteInt(byte[] target, int offset, int value)
    {
        target[offset] = (byte)(value >> 24);
        target[offset + 1] = (byte)(value >> 16);
        target[offset + 2] = (byte)(value >> 8);
        target[offset + 3] = (byte)value;
    }

    private static uint Crc32(byte[] first, byte[] second)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var part in new[] { first, second })
        {
            foreach (var value in part)
            {
                crc ^= value;
                for (var bit = 0; bit < 8; bit++)
                {
                    crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
                }
            }
        }

        return ~crc;
    }
}
