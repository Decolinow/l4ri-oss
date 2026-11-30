using System.IO.Compression;
using System.Text;
using Xunit;

namespace Lari.AI.Documents.Tests.Fixtures;

/// <summary>Builds small, valid workbooks from raw SpreadsheetML, so a test states exactly which markup the parser must read.</summary>
internal static class XlsxFixture
{
    /// <summary>A numeric cell with a number format ("0.00", "0%", "dd/mm/yyyy"...); the value is the stored number (a date is a serial).</summary>
    public readonly record struct Num(double Value, string? Format = null);

    public sealed class Sheet
    {
        public required string Name { get; init; }
        /// <summary>Row i is row i+1 of the sheet; an empty array is a row that is not written (a gap).</summary>
        public object?[][] Rows { get; init; } = [];
        public string State { get; init; } = "visible";
        public string[] Merges { get; init; } = [];
        /// <summary>Cell comments: (cell, author, text).</summary>
        public (string Cell, string Author, string Text)[] Comments { get; init; } = [];
        public string? ChartTitle { get; init; }
        public string[] ChartSeries { get; init; } = [];
        public string? ChartAxisTitle { get; init; }
        public bool WithImage { get; init; }
    }

    public static byte[] Build(
        Sheet[] sheets,
        (string Name, string Formula, int? LocalSheet)[]? definedNames = null,
        string? coreProperties = null)
    {
        var formats = new List<string>();
        int StyleOf(string? format)
        {
            if (format is null) return 0;
            var i = formats.IndexOf(format);
            if (i < 0) { formats.Add(format); i = formats.Count - 1; }
            return i + 1;
        }

        var entries = new List<(string Name, byte[] Data)>();
        var overrides = new StringBuilder();
        var workbookRels = new StringBuilder();
        var sheetElements = new StringBuilder();

        for (var index = 0; index < sheets.Length; index++)
        {
            var sheet = sheets[index];
            var n = index + 1;
            var sheetRels = new StringBuilder();
            var tail = new StringBuilder();

            var rowsXml = new StringBuilder();
            for (var r = 0; r < sheet.Rows.Length; r++)
            {
                var row = sheet.Rows[r];
                if (row.Length == 0) continue;
                rowsXml.Append($"<row r=\"{r + 1}\">");
                for (var c = 0; c < row.Length; c++)
                {
                    var reference = $"{(char)('A' + c)}{r + 1}";
                    switch (row[c])
                    {
                        case null:
                            break;
                        case string text:
                            rowsXml.Append($"<c r=\"{reference}\" t=\"inlineStr\"><is><t xml:space=\"preserve\">{DocxFixture.Esc(text)}</t></is></c>");
                            break;
                        case bool flag:
                            rowsXml.Append($"<c r=\"{reference}\" t=\"b\"><v>{(flag ? 1 : 0)}</v></c>");
                            break;
                        case Num num:
                            rowsXml.Append($"<c r=\"{reference}\" s=\"{StyleOf(num.Format)}\"><v>{num.Value.ToString("R", System.Globalization.CultureInfo.InvariantCulture)}</v></c>");
                            break;
                        case int or double:
                            rowsXml.Append($"<c r=\"{reference}\"><v>{Convert.ToDouble(row[c]).ToString("R", System.Globalization.CultureInfo.InvariantCulture)}</v></c>");
                            break;
                    }
                }

                rowsXml.Append("</row>");
            }

            if (sheet.Merges.Length > 0)
            {
                tail.Append($"<mergeCells count=\"{sheet.Merges.Length}\">{string.Concat(sheet.Merges.Select(m => $"<mergeCell ref=\"{m}\"/>"))}</mergeCells>");
            }

            if (sheet.ChartTitle is not null || sheet.WithImage)
            {
                tail.Append("<drawing r:id=\"rIdDrawing\"/>");
                sheetRels.Append("<Relationship Id=\"rIdDrawing\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/drawing\" Target=\"../drawings/drawing" + n + ".xml\"/>");
                overrides.Append($"<Override PartName=\"/xl/drawings/drawing{n}.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.drawing+xml\"/>");
                var drawingRels = new StringBuilder();
                if (sheet.ChartTitle is not null)
                {
                    drawingRels.Append($"<Relationship Id=\"rIdChart\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/chart\" Target=\"../charts/chart{n}.xml\"/>");
                    overrides.Append($"<Override PartName=\"/xl/charts/chart{n}.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.drawingml.chart+xml\"/>");
                    entries.Add(($"xl/charts/chart{n}.xml", Utf8(ChartXml(sheet))));
                }

                if (sheet.WithImage)
                {
                    drawingRels.Append($"<Relationship Id=\"rIdImage\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/image\" Target=\"../media/image{n}.png\"/>");
                    entries.Add(($"xl/media/image{n}.png", Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR4nGP4z8DwHwAFAAH/q842iQAAAABJRU5ErkJggg==")));
                }

                entries.Add(($"xl/drawings/drawing{n}.xml", Utf8("<xdr:wsDr xmlns:xdr=\"http://schemas.openxmlformats.org/drawingml/2006/spreadsheetDrawing\"/>")));
                entries.Add(($"xl/drawings/_rels/drawing{n}.xml.rels", Utf8($"<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">{drawingRels}</Relationships>")));
            }

            if (sheet.Comments.Length > 0)
            {
                var authors = sheet.Comments.Select(c => c.Author).Distinct().ToList();
                var commentsXml = "<comments xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"><authors>" +
                    string.Concat(authors.Select(a => $"<author>{DocxFixture.Esc(a)}</author>")) + "</authors><commentList>" +
                    string.Concat(sheet.Comments.Select(c =>
                        $"<comment ref=\"{c.Cell}\" authorId=\"{authors.IndexOf(c.Author)}\"><text><r><t xml:space=\"preserve\">{DocxFixture.Esc(c.Text)}</t></r></text></comment>")) +
                    "</commentList></comments>";
                entries.Add(($"xl/comments{n}.xml", Utf8(commentsXml)));
                overrides.Append($"<Override PartName=\"/xl/comments{n}.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.comments+xml\"/>");
                sheetRels.Append("<Relationship Id=\"rIdComments\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/comments\" Target=\"../comments" + n + ".xml\"/>");
            }

            var sheetXml = "<worksheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\">" +
                (rowsXml.Length > 0 ? $"<sheetData>{rowsXml}</sheetData>" : "<sheetData/>") + tail + "</worksheet>";
            entries.Add(($"xl/worksheets/sheet{n}.xml", Utf8(sheetXml)));
            if (sheetRels.Length > 0)
            {
                entries.Add(($"xl/worksheets/_rels/sheet{n}.xml.rels", Utf8($"<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">{sheetRels}</Relationships>")));
            }

            overrides.Append($"<Override PartName=\"/xl/worksheets/sheet{n}.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml\"/>");
            workbookRels.Append($"<Relationship Id=\"rIdSheet{n}\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet\" Target=\"worksheets/sheet{n}.xml\"/>");
            sheetElements.Append($"<sheet name=\"{DocxFixture.Esc(sheet.Name)}\" sheetId=\"{n}\"{(sheet.State == "visible" ? "" : $" state=\"{sheet.State}\"")} r:id=\"rIdSheet{n}\"/>");
        }

        var names = definedNames is null
            ? ""
            : "<definedNames>" + string.Concat(definedNames.Select(d =>
                $"<definedName name=\"{d.Name}\"{(d.LocalSheet is { } l ? $" localSheetId=\"{l}\"" : "")}>{DocxFixture.Esc(d.Formula)}</definedName>")) + "</definedNames>";

        var workbook = "<workbook xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\">" +
            $"<sheets>{sheetElements}</sheets>{names}</workbook>";

        var numFmts = formats.Count == 0
            ? ""
            : $"<numFmts count=\"{formats.Count}\">{string.Concat(formats.Select((f, i) => $"<numFmt numFmtId=\"{164 + i}\" formatCode=\"{DocxFixture.Esc(f)}\"/>"))}</numFmts>";
        var xfs = "<xf numFmtId=\"0\" fontId=\"0\" fillId=\"0\" borderId=\"0\" xfId=\"0\"/>" +
            string.Concat(formats.Select((_, i) => $"<xf numFmtId=\"{164 + i}\" fontId=\"0\" fillId=\"0\" borderId=\"0\" xfId=\"0\" applyNumberFormat=\"1\"/>"));
        var styles = "<styleSheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\">" + numFmts +
            "<fonts count=\"1\"><font><sz val=\"11\"/><name val=\"Calibri\"/></font></fonts>" +
            "<fills count=\"2\"><fill><patternFill patternType=\"none\"/></fill><fill><patternFill patternType=\"gray125\"/></fill></fills>" +
            "<borders count=\"1\"><border><left/><right/><top/><bottom/><diagonal/></border></borders>" +
            "<cellStyleXfs count=\"1\"><xf numFmtId=\"0\" fontId=\"0\" fillId=\"0\" borderId=\"0\"/></cellStyleXfs>" +
            $"<cellXfs count=\"{formats.Count + 1}\">{xfs}</cellXfs></styleSheet>";

        var rootRels = "<Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" Target=\"xl/workbook.xml\"/>";
        var contentTypes = "<Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/><Default Extension=\"xml\" ContentType=\"application/xml\"/><Default Extension=\"png\" ContentType=\"image/png\"/>" +
            "<Override PartName=\"/xl/workbook.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml\"/>" +
            "<Override PartName=\"/xl/styles.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml\"/>" + overrides;
        if (coreProperties is not null)
        {
            rootRels += "<Relationship Id=\"rId2\" Type=\"http://schemas.openxmlformats.org/package/2006/relationships/metadata/core-properties\" Target=\"docProps/core.xml\"/>";
            contentTypes += "<Override PartName=\"/docProps/core.xml\" ContentType=\"application/vnd.openxmlformats-package.core-properties+xml\"/>";
            entries.Add(("docProps/core.xml", Utf8(coreProperties)));
        }

        entries.Add(("[Content_Types].xml", Utf8($"<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\">{contentTypes}</Types>")));
        entries.Add(("_rels/.rels", Utf8($"<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">{rootRels}</Relationships>")));
        entries.Add(("xl/workbook.xml", Utf8(workbook)));
        entries.Add(("xl/_rels/workbook.xml.rels", Utf8(
            $"<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">{workbookRels}<Relationship Id=\"rIdStyles\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles\" Target=\"styles.xml\"/></Relationships>")));
        entries.Add(("xl/styles.xml", Utf8(styles)));

        using var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, data) in entries)
            {
                var entry = archive.CreateEntry(name, CompressionLevel.Fastest);
                using var entryStream = entry.Open();
                entryStream.Write(data);
            }
        }

        return stream.ToArray();
    }

    private static string ChartXml(Sheet sheet)
    {
        static string Title(string text) =>
            $"<c:title><c:tx><c:rich><a:bodyPr/><a:p><a:r><a:t>{DocxFixture.Esc(text)}</a:t></a:r></a:p></c:rich></c:tx></c:title>";
        var series = string.Concat(sheet.ChartSeries.Select((s, i) =>
            $"<c:ser><c:idx val=\"{i}\"/><c:order val=\"{i}\"/><c:tx><c:strRef><c:f>Data!$B${i + 1}</c:f><c:strCache><c:ptCount val=\"1\"/><c:pt idx=\"0\"><c:v>{DocxFixture.Esc(s)}</c:v></c:pt></c:strCache></c:strRef></c:tx></c:ser>"));
        return "<c:chartSpace xmlns:c=\"http://schemas.openxmlformats.org/drawingml/2006/chart\" xmlns:a=\"http://schemas.openxmlformats.org/drawingml/2006/main\">" +
            $"<c:chart>{Title(sheet.ChartTitle!)}<c:plotArea><c:barChart><c:barDir val=\"col\"/>{series}</c:barChart>" +
            (sheet.ChartAxisTitle is null ? "" : $"<c:catAx><c:axId val=\"1\"/>{Title(sheet.ChartAxisTitle)}</c:catAx>") +
            "</c:plotArea></c:chart></c:chartSpace>";
    }

    private static byte[] Utf8(string xml) => new UTF8Encoding(false).GetBytes("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" + xml);

    // ---- parsing shortcuts --------------------------------------------------------------------------------------

    public static async Task<Lari.AI.Core.Documents.Domain.DocumentModel> ModelOf(byte[] xlsx, ExcelParseOptions? options = null)
    {
        await using var stream = new MemoryStream(xlsx);
        return await new ExcelParser(options).ParseStructuredAsync(stream, "fixture.xlsx", TestContext.Current.CancellationToken);
    }

    public static async Task<string> TextOf(byte[] xlsx, ExcelParseOptions? options = null)
    {
        await using var stream = new MemoryStream(xlsx);
        return (await new ExcelParser(options).ParseAsync(stream, "fixture.xlsx", TestContext.Current.CancellationToken)).Text;
    }
}
