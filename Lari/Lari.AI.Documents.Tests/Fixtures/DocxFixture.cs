using System.IO.Compression;
using System.Security;
using System.Text;
using Xunit;

namespace Lari.AI.Documents.Tests.Fixtures;

/// <summary>
/// Builds small, valid Word packages from raw WordprocessingML so that a test states exactly which markup the parser
/// must read. Nothing binary is committed: every fixture is generated in memory.
/// </summary>
internal static class DocxFixture
{
    public const string Ns =
        "xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\" " +
        "xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\" " +
        "xmlns:mc=\"http://schemas.openxmlformats.org/markup-compatibility/2006\" " +
        "xmlns:wp=\"http://schemas.openxmlformats.org/drawingml/2006/wordprocessingDrawing\" " +
        "xmlns:a=\"http://schemas.openxmlformats.org/drawingml/2006/main\" " +
        "xmlns:wps=\"http://schemas.microsoft.com/office/word/2010/wordprocessingShape\" " +
        "xmlns:v=\"urn:schemas-microsoft-com:vml\"";

    public static string Esc(string text) => SecurityElement.Escape(text) ?? string.Empty;

    // ---- inline and block helpers -------------------------------------------------------------------------------

    public static string R(string text) => $"<w:r><w:t xml:space=\"preserve\">{Esc(text)}</w:t></w:r>";

    public static string P(string text, string? style = null) => PX(R(text), style);

    public static string PX(string innerXml, string? style = null, string? numbering = null)
    {
        var props = (style is null ? "" : $"<w:pStyle w:val=\"{style}\"/>") + (numbering ?? "");
        return $"<w:p>{(props.Length == 0 ? "" : $"<w:pPr>{props}</w:pPr>")}{innerXml}</w:p>";
    }

    public static string Num(int id, int level = 0) =>
        $"<w:numPr><w:ilvl w:val=\"{level}\"/><w:numId w:val=\"{id}\"/></w:numPr>";

    public static string Item(string text, int numId, int level = 0) =>
        PX(R(text), "ListParagraph", Num(numId, level));

    public static string Link(string relId, string text) =>
        $"<w:hyperlink r:id=\"{relId}\">{R(text)}</w:hyperlink>";

    public static string FootnoteRef(int id) =>
        $"<w:r><w:rPr><w:rStyle w:val=\"FootnoteReference\"/></w:rPr><w:footnoteReference w:id=\"{id}\"/></w:r>";

    public static string EndnoteRef(int id) =>
        $"<w:r><w:rPr><w:rStyle w:val=\"EndnoteReference\"/></w:rPr><w:endnoteReference w:id=\"{id}\"/></w:r>";

    public static string Cell(string text, int span = 1, string? vMerge = null)
    {
        var props = (span > 1 ? $"<w:gridSpan w:val=\"{span}\"/>" : "") +
            (vMerge == "restart" ? "<w:vMerge w:val=\"restart\"/>" : vMerge == "continue" ? "<w:vMerge/>" : "");
        return $"<w:tc>{(props.Length == 0 ? "" : $"<w:tcPr>{props}</w:tcPr>")}{(text.Length == 0 ? "<w:p/>" : P(text))}</w:tc>";
    }

    public static string CellXml(string blocksXml) => $"<w:tc>{blocksXml}</w:tc>";

    public static string Row(params string[] cells) => $"<w:tr>{string.Concat(cells)}</w:tr>";

    public static string Table(params string[] rows) => $"<w:tbl><w:tblPr/>{string.Concat(rows)}</w:tbl>";

    public static string TextBox(string paragraphsXml, bool withFallback = true)
    {
        var fallback = withFallback
            ? $"<mc:Fallback><w:pict><v:shape><v:textbox><w:txbxContent>{paragraphsXml}</w:txbxContent></v:textbox></v:shape></w:pict></mc:Fallback>"
            : "";
        return "<w:r><mc:AlternateContent><mc:Choice Requires=\"wps\"><w:drawing><wp:inline><wp:docPr id=\"1\" name=\"Text Box 1\"/>" +
            "<a:graphic><a:graphicData uri=\"http://schemas.microsoft.com/office/word/2010/wordprocessingShape\"><wps:wsp><wps:txbx>" +
            $"<w:txbxContent>{paragraphsXml}</w:txbxContent></wps:txbx></wps:wsp></a:graphicData></a:graphic></wp:inline></w:drawing></mc:Choice>{fallback}</mc:AlternateContent></w:r>";
    }

    // ---- package ------------------------------------------------------------------------------------------------

    public sealed class Parts
    {
        public string? HeaderXml { get; init; }
        public string? FooterXml { get; init; }
        public string[] ExtraHeaders { get; init; } = [];
        public string? FootnotesXml { get; init; }
        public string? EndnotesXml { get; init; }
        public string? CommentsXml { get; init; }
        public string? StylesXml { get; init; }
        public string? NumberingXml { get; init; }
        public string? CorePropertiesXml { get; init; }
        public (string Id, string Url)[] Links { get; init; } = [];
        public string? SectionXml { get; init; }
    }

    public static string Footnote(int id, string text, bool endnote = false)
    {
        var tag = endnote ? "endnote" : "footnote";
        var mark = endnote ? "<w:endnoteRef/>" : "<w:footnoteRef/>";
        return $"<w:{tag} w:id=\"{id}\"><w:p><w:r>{mark}</w:r>{R(" " + text)}</w:p></w:{tag}>";
    }

    public static string FootnotesPart(params string[] notes) =>
        $"<w:footnotes {Ns}><w:footnote w:type=\"separator\" w:id=\"-1\"><w:p><w:r><w:separator/></w:r></w:p></w:footnote>" +
        $"<w:footnote w:type=\"continuationSeparator\" w:id=\"0\"><w:p><w:r><w:continuationSeparator/></w:r></w:p></w:footnote>{string.Concat(notes)}</w:footnotes>";

    public static string EndnotesPart(params string[] notes) =>
        $"<w:endnotes {Ns}><w:endnote w:type=\"separator\" w:id=\"-1\"><w:p><w:r><w:separator/></w:r></w:p></w:endnote>" +
        $"<w:endnote w:type=\"continuationSeparator\" w:id=\"0\"><w:p><w:r><w:continuationSeparator/></w:r></w:p></w:endnote>{string.Concat(notes)}</w:endnotes>";

    public static string DefaultStyles =>
        $"<w:styles {Ns}>" +
        "<w:style w:type=\"paragraph\" w:default=\"1\" w:styleId=\"Normal\"><w:name w:val=\"Normal\"/></w:style>" +
        "<w:style w:type=\"paragraph\" w:styleId=\"Heading1\"><w:name w:val=\"heading 1\"/><w:basedOn w:val=\"Normal\"/><w:pPr><w:outlineLvl w:val=\"0\"/></w:pPr></w:style>" +
        "<w:style w:type=\"paragraph\" w:styleId=\"Heading2\"><w:name w:val=\"heading 2\"/><w:basedOn w:val=\"Normal\"/><w:pPr><w:outlineLvl w:val=\"1\"/></w:pPr></w:style>" +
        "<w:style w:type=\"paragraph\" w:styleId=\"Heading3\"><w:name w:val=\"heading 3\"/><w:basedOn w:val=\"Normal\"/><w:pPr><w:outlineLvl w:val=\"2\"/></w:pPr></w:style>" +
        "<w:style w:type=\"paragraph\" w:styleId=\"ListParagraph\"><w:name w:val=\"List Paragraph\"/><w:basedOn w:val=\"Normal\"/></w:style>" +
        "</w:styles>";

    /// <summary>Numbering: 1 is a bulleted list, 2 a decimal list, 3 a lower-letter list, 4 a decimal list that starts at 5.</summary>
    public static string DefaultNumbering
    {
        get
        {
            static string Levels(string format, int start = 1) => string.Concat(Enumerable.Range(0, 3).Select(level =>
                $"<w:lvl w:ilvl=\"{level}\"><w:start w:val=\"{start}\"/><w:numFmt w:val=\"{format}\"/><w:lvlText w:val=\"%{level + 1}.\"/></w:lvl>"));
            return $"<w:numbering {Ns}>" +
                $"<w:abstractNum w:abstractNumId=\"0\">{Levels("bullet")}</w:abstractNum>" +
                $"<w:abstractNum w:abstractNumId=\"1\">{Levels("decimal")}</w:abstractNum>" +
                $"<w:abstractNum w:abstractNumId=\"2\">{Levels("lowerLetter")}</w:abstractNum>" +
                $"<w:abstractNum w:abstractNumId=\"3\">{Levels("decimal", 5)}</w:abstractNum>" +
                "<w:num w:numId=\"1\"><w:abstractNumId w:val=\"0\"/></w:num>" +
                "<w:num w:numId=\"2\"><w:abstractNumId w:val=\"1\"/></w:num>" +
                "<w:num w:numId=\"3\"><w:abstractNumId w:val=\"2\"/></w:num>" +
                "<w:num w:numId=\"4\"><w:abstractNumId w:val=\"3\"/></w:num>" +
                "<w:num w:numId=\"5\"><w:abstractNumId w:val=\"1\"/></w:num>" +
                "</w:numbering>";
        }
    }

    public static byte[] Build(string bodyXml, Parts? parts = null)
    {
        parts ??= new Parts();
        var rels = new List<string>
        {
            Rel("rIdStyles", "styles", "styles.xml"),
            Rel("rIdNumbering", "numbering", "numbering.xml")
        };
        var overrides = new List<string>
        {
            Override("/word/document.xml", "wordprocessingml.document.main"),
            Override("/word/styles.xml", "wordprocessingml.styles"),
            Override("/word/numbering.xml", "wordprocessingml.numbering")
        };
        var files = new List<(string Name, string Data)>();
        var sect = parts.SectionXml ?? "";

        void Add(string relId, string relType, string name, string contentType, string xml)
        {
            rels.Add(Rel(relId, relType, name));
            overrides.Add(Override("/word/" + name, contentType));
            files.Add(("word/" + name, xml));
        }

        if (parts.HeaderXml is not null)
        {
            Add("rIdHeader", "header", "header1.xml", "wordprocessingml.header", $"<w:hdr {Ns}>{parts.HeaderXml}</w:hdr>");
            sect += "<w:headerReference w:type=\"default\" r:id=\"rIdHeader\"/>";
        }

        for (var i = 0; i < parts.ExtraHeaders.Length; i++)
        {
            Add($"rIdHeaderX{i}", "header", $"headerx{i}.xml", "wordprocessingml.header", $"<w:hdr {Ns}>{parts.ExtraHeaders[i]}</w:hdr>");
        }

        if (parts.FooterXml is not null)
        {
            Add("rIdFooter", "footer", "footer1.xml", "wordprocessingml.footer", $"<w:ftr {Ns}>{parts.FooterXml}</w:ftr>");
            sect += "<w:footerReference w:type=\"default\" r:id=\"rIdFooter\"/>";
        }

        if (parts.FootnotesXml is not null)
        {
            Add("rIdFootnotes", "footnotes", "footnotes.xml", "wordprocessingml.footnotes", parts.FootnotesXml);
        }

        if (parts.EndnotesXml is not null)
        {
            Add("rIdEndnotes", "endnotes", "endnotes.xml", "wordprocessingml.endnotes", parts.EndnotesXml);
        }

        if (parts.CommentsXml is not null)
        {
            Add("rIdComments", "comments", "comments.xml", "wordprocessingml.comments", parts.CommentsXml);
        }

        foreach (var (id, url) in parts.Links)
        {
            rels.Add($"<Relationship Id=\"{id}\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/hyperlink\" Target=\"{Esc(url)}\" TargetMode=\"External\"/>");
        }

        var document = $"<w:document {Ns}><w:body>{bodyXml}<w:sectPr>{sect}<w:pgSz w:w=\"11906\" w:h=\"16838\"/></w:sectPr></w:body></w:document>";
        var rootRels = new StringBuilder("<Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" Target=\"word/document.xml\"/>");
        var contentTypes = "<Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/><Default Extension=\"xml\" ContentType=\"application/xml\"/>" + string.Concat(overrides);
        if (parts.CorePropertiesXml is not null)
        {
            rootRels.Append("<Relationship Id=\"rId2\" Type=\"http://schemas.openxmlformats.org/package/2006/relationships/metadata/core-properties\" Target=\"docProps/core.xml\"/>");
            contentTypes += "<Override PartName=\"/docProps/core.xml\" ContentType=\"application/vnd.openxmlformats-package.core-properties+xml\"/>";
            files.Add(("docProps/core.xml", parts.CorePropertiesXml));
        }

        files.Add(("[Content_Types].xml", $"<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\">{contentTypes}</Types>"));
        files.Add(("_rels/.rels", $"<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">{rootRels}</Relationships>"));
        files.Add(("word/document.xml", document));
        files.Add(("word/_rels/document.xml.rels", $"<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">{string.Concat(rels)}</Relationships>"));
        files.Add(("word/styles.xml", parts.StylesXml ?? DefaultStyles));
        files.Add(("word/numbering.xml", parts.NumberingXml ?? DefaultNumbering));

        return Zip(files);
    }

    public static string CoreProperties(string? title = null, string? creator = null, string? subject = null, string? keywords = null, string? created = null) =>
        "<cp:coreProperties xmlns:cp=\"http://schemas.openxmlformats.org/package/2006/metadata/core-properties\" " +
        "xmlns:dc=\"http://purl.org/dc/elements/1.1/\" xmlns:dcterms=\"http://purl.org/dc/terms/\" xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\">" +
        (title is null ? "" : $"<dc:title>{Esc(title)}</dc:title>") +
        (subject is null ? "" : $"<dc:subject>{Esc(subject)}</dc:subject>") +
        (creator is null ? "" : $"<dc:creator>{Esc(creator)}</dc:creator>") +
        (keywords is null ? "" : $"<cp:keywords>{Esc(keywords)}</cp:keywords>") +
        (created is null ? "" : $"<dcterms:created xsi:type=\"dcterms:W3CDTF\">{created}</dcterms:created>") +
        "</cp:coreProperties>";

    private static string Rel(string id, string type, string target) =>
        $"<Relationship Id=\"{id}\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/{type}\" Target=\"{target}\"/>";

    private static string Override(string part, string kind) =>
        $"<Override PartName=\"{part}\" ContentType=\"application/vnd.openxmlformats-officedocument.{kind}+xml\"/>";

    internal static byte[] Zip(IEnumerable<(string Name, string Data)> files)
    {
        using var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, data) in files)
            {
                var entry = archive.CreateEntry(name, CompressionLevel.Fastest);
                using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
                writer.Write("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" + data);
            }
        }

        return stream.ToArray();
    }

    // ---- parsing shortcuts --------------------------------------------------------------------------------------

    public static async Task<string> TextOf(byte[] docx, DocxParseOptions? options = null)
    {
        await using var stream = new MemoryStream(docx);
        var content = await new DocxParser(options).ParseAsync(stream, "fixture.docx", TestContext.Current.CancellationToken);
        return content.Text;
    }

    public static async Task<Lari.AI.Core.Documents.Domain.DocumentModel> ModelOf(byte[] docx, DocxParseOptions? options = null)
    {
        await using var stream = new MemoryStream(docx);
        return await new DocxParser(options).ParseStructuredAsync(stream, "fixture.docx", TestContext.Current.CancellationToken);
    }
}
