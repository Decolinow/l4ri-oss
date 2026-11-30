using Lari.AI.Core.Documents.Domain;
using Lari.AI.Documents.Tests.Fixtures;
using Xunit;
using static Lari.AI.Documents.Tests.Fixtures.DocxFixture;

namespace Lari.AI.Documents.Tests;

/// <summary>Inline and block content of a Word body that a plain <c>InnerText</c> read loses or corrupts.</summary>
public sealed class DocxInlineContentTests
{
    private const string Fld = "<w:r><w:fldChar w:fldCharType=\"{0}\"/></w:r>";

    private static string Field(string instruction, string result) =>
        string.Format(Fld, "begin") +
        $"<w:r><w:instrText xml:space=\"preserve\"> {instruction} </w:instrText></w:r>" +
        string.Format(Fld, "separate") + R(result) + string.Format(Fld, "end");

    [Fact]
    public async Task PlainDocument_KeepsHeadingsParagraphsAndLinks()
    {
        var docx = Build(
            P("Guide", "Heading1") + P("First line.") + P("Second line.") +
            PX(R("See ") + Link("rId9", "the portal") + R(".")),
            new Parts { Links = [("rId9", "https://example.org/portal")] });

        var text = await TextOf(docx);

        Assert.Equal("# Guide\nFirst line.\nSecond line.\nSee [the portal](https://example.org/portal).\n\n", text);
    }

    [Fact]
    public async Task TabsAndLineBreaksSeparateWords()
    {
        var docx = Build(PX(
            "<w:r><w:t>Name</w:t><w:tab/><w:t>Value</w:t></w:r>" +
            "<w:r><w:t>first</w:t><w:br/><w:t>second</w:t></w:r>"));

        var text = await TextOf(docx);

        Assert.Contains("Name Value", text);
        Assert.Contains("first\nsecond", text);
        Assert.DoesNotContain("NameValue", text);
    }

    [Fact]
    public async Task NoBreakHyphenAndPageBreakKeepWordsApart()
    {
        var docx = Build(PX("<w:r><w:t>e</w:t><w:noBreakHyphen/><w:t>mail</w:t><w:br w:type=\"page\"/><w:t>next</w:t></w:r>"));

        Assert.Contains("e-mail next", await TextOf(docx));
    }

    [Fact]
    public async Task InsertedTextIsRead_DeletedTextIsDroppedByDefault()
    {
        var body = P("Plain") +
            PX(R("Price is ") +
               "<w:del w:id=\"1\" w:author=\"A\"><w:r><w:delText xml:space=\"preserve\">100</w:delText></w:r></w:del>" +
               "<w:ins w:id=\"2\" w:author=\"A\"><w:r><w:t>120</w:t></w:r></w:ins>" +
               R(" euros."));

        var text = await TextOf(Build(body));

        Assert.Contains("Price is 120 euros.", text);
        Assert.DoesNotContain("100", text);
    }

    [Fact]
    public async Task TrackedDeletionsCanBeIncludedAndAreMarked()
    {
        var body = PX(R("Price is ") +
            "<w:del w:id=\"1\" w:author=\"A\"><w:r><w:delText xml:space=\"preserve\">100</w:delText></w:r></w:del>" +
            "<w:ins w:id=\"2\" w:author=\"A\"><w:r><w:t>120</w:t></w:r></w:ins>");

        var text = await TextOf(Build(body), new DocxParseOptions { IncludeTrackedDeletions = true });

        Assert.Contains("Price is ~~100~~120", text);
    }

    [Fact]
    public async Task MovedTextIsReadAtItsNewPlaceOnly()
    {
        var body = PX(
            "<w:moveFrom w:id=\"1\" w:author=\"A\"><w:r><w:t>old place</w:t></w:r></w:moveFrom>" +
            "<w:moveTo w:id=\"2\" w:author=\"A\"><w:r><w:t>new place</w:t></w:r></w:moveTo>");

        var text = await TextOf(Build(body));

        Assert.Contains("new place", text);
        Assert.DoesNotContain("old place", text);
    }

    [Fact]
    public async Task FieldInstructionsAreNotPrinted_AndResultsAreKept()
    {
        var body = PX(R("Page ") + Field("PAGE \\* MERGEFORMAT", "7") + R(" of ") + Field("NUMPAGES", "12")) +
            PX(Field("HYPERLINK \"https://example.org/spec\"", "the spec")) +
            PX(Field("HYPERLINK \\l \"_Toc1\"", "Chapter one")) +
            PX("<w:fldSimple w:instr=\" DATE \\@ &quot;d MMMM yyyy&quot; \"><w:r><w:t>5 May 2026</w:t></w:r></w:fldSimple>");

        var text = await TextOf(Build(body));

        Assert.DoesNotContain("MERGEFORMAT", text);
        Assert.DoesNotContain("NUMPAGES", text);
        Assert.DoesNotContain("_Toc1", text);
        Assert.Contains("Page 7 of 12", text);
        Assert.Contains("[the spec](https://example.org/spec)", text);
        Assert.Contains("Chapter one", text);
        Assert.Contains("5 May 2026", text);
    }

    [Fact]
    public async Task SimpleHyperlinkField_BecomesALink()
    {
        var body = PX("<w:fldSimple w:instr=\"HYPERLINK &quot;https://example.org/x&quot;\"><w:r><w:t>label</w:t></w:r></w:fldSimple>");

        Assert.Contains("[label](https://example.org/x)", await TextOf(Build(body)));
    }

    [Fact]
    public async Task InlineContentControls_AreReadUnlessTheyShowAPlaceholder()
    {
        var body = PX(R("Client: ") +
            "<w:sdt><w:sdtPr><w:alias w:val=\"client\"/></w:sdtPr><w:sdtContent><w:r><w:t>Acme Harbour Ltd</w:t></w:r></w:sdtContent></w:sdt>") +
            PX("<w:sdt><w:sdtPr><w:showingPlcHdr/></w:sdtPr><w:sdtContent><w:r><w:t>Click here to enter text.</w:t></w:r></w:sdtContent></w:sdt>" +
               R("After."));

        var text = await TextOf(Build(body));

        Assert.Contains("Client: Acme Harbour Ltd", text);
        Assert.DoesNotContain("Click here", text);
        Assert.Contains("After.", text);
    }

    [Fact]
    public async Task BlockContentControl_WrappingParagraphsAndTable_IsRead()
    {
        var body =
            "<w:sdt><w:sdtPr><w:docPartObj><w:docPartGallery w:val=\"Cover Pages\"/></w:docPartObj></w:sdtPr><w:sdtContent>" +
            P("Annual Report", "Heading1") + P("Prepared by the harbour office.") +
            Table(Row(Cell("Key"), Cell("Value")), Row(Cell("Code"), Cell("CVR-4410"))) +
            "</w:sdtContent></w:sdt>" +
            "<w:sdt><w:sdtPr><w:showingPlcHdr/></w:sdtPr><w:sdtContent>" + P("Placeholder text of an empty control.") + "</w:sdtContent></w:sdt>";

        var model = await ModelOf(Build(body));
        var text = await TextOf(Build(body));

        Assert.Contains(model.Blocks, b => b is HeadingBlock { Text: "Annual Report" });
        Assert.Contains("Prepared by the harbour office.", text);
        Assert.Contains("| Code | CVR-4410 |", text);
        Assert.DoesNotContain("Placeholder text", text);
    }

    [Fact]
    public async Task SmartTagsAndCustomXmlRuns_AreRead()
    {
        var body = PX("<w:smartTag w:uri=\"urn:x\" w:element=\"place\"><w:r><w:t>Lisbon</w:t></w:r></w:smartTag>" +
                      "<w:customXml w:uri=\"urn:y\" w:element=\"v\"><w:r><w:t> harbour</w:t></w:r></w:customXml>");

        Assert.Contains("Lisbon harbour", await TextOf(Build(body)));
    }

    [Fact]
    public async Task TextBox_IsReadOnceInAMarkedBlockAfterItsAnchorParagraph()
    {
        var body = P("Anchor paragraph.") +
            PX(R("Paragraph with a box. ") + TextBox(P("Box heading") + P("Box body text BX-7741."))) +
            P("After the box.");

        var text = await TextOf(Build(body));

        Assert.Equal(1, CountOf(text, "BX-7741"));
        Assert.Contains("[Text box] Box heading\nBox body text BX-7741.", text);
        Assert.True(text.IndexOf("Paragraph with a box.", StringComparison.Ordinal) < text.IndexOf("[Text box]", StringComparison.Ordinal));
        Assert.True(text.IndexOf("[Text box]", StringComparison.Ordinal) < text.IndexOf("After the box.", StringComparison.Ordinal));
        Assert.DoesNotContain("Paragraph with a box. Box", text);
    }

    [Fact]
    public async Task TextBoxWithoutAlternateContent_IsReadOnce()
    {
        var body = PX("<w:r><w:pict><v:shape><v:textbox><w:txbxContent>" + P("Legacy box BX-1002.") + "</w:txbxContent></v:textbox></v:shape></w:pict></w:r>");

        var text = await TextOf(Build(body));

        Assert.Equal(1, CountOf(text, "BX-1002"));
        Assert.Contains("[Text box] Legacy box BX-1002.", text);
    }

    [Fact]
    public async Task HiddenText_IsSkippedByDefaultAndReadOnRequest()
    {
        var body = PX(R("Visible") +
            "<w:r><w:rPr><w:vanish/></w:rPr><w:t>secret-note-77</w:t></w:r>" +
            "<w:r><w:rPr><w:vanish w:val=\"0\"/></w:rPr><w:t xml:space=\"preserve\"> shown</w:t></w:r>");

        var defaultText = await TextOf(Build(body));
        var withHidden = await TextOf(Build(body), new DocxParseOptions { IncludeHiddenText = true });

        Assert.Contains("Visible shown", defaultText);
        Assert.DoesNotContain("secret-note-77", defaultText);
        Assert.Contains("secret-note-77", withHidden);
    }

    [Fact]
    public async Task HeadingsAreResolvedFromTheStyleNameAndTheStyleChain()
    {
        var styles = $"<w:styles {Ns}>" +
            "<w:style w:type=\"paragraph\" w:default=\"1\" w:styleId=\"Normal\"><w:name w:val=\"Normal\"/></w:style>" +
            "<w:style w:type=\"paragraph\" w:styleId=\"Titre1\"><w:name w:val=\"heading 1\"/><w:basedOn w:val=\"Normal\"/></w:style>" +
            "<w:style w:type=\"paragraph\" w:styleId=\"Titre2\"><w:name w:val=\"heading 2\"/><w:basedOn w:val=\"Normal\"/></w:style>" +
            "<w:style w:type=\"paragraph\" w:styleId=\"Capitulo\"><w:name w:val=\"Capitulo\"/><w:basedOn w:val=\"Titre2\"/></w:style>" +
            "<w:style w:type=\"paragraph\" w:styleId=\"Outlined\"><w:name w:val=\"Outlined\"/><w:basedOn w:val=\"Normal\"/><w:pPr><w:outlineLvl w:val=\"2\"/></w:pPr></w:style>" +
            "</w:styles>";
        var body = P("Visão geral", "Titre1") + P("Corpo A.") + P("Operação", "Capitulo") + P("Corpo B.") + P("Detalhe", "Outlined") +
            PX(R("Direct outline") , null, "<w:outlineLvl w:val=\"1\"/>");

        var model = await ModelOf(Build(body, new Parts { StylesXml = styles }));

        Assert.Equal(
            [(1, "Visão geral"), (2, "Operação"), (3, "Detalhe"), (2, "Direct outline")],
            model.Blocks.OfType<HeadingBlock>().Select(h => (h.Level, h.Text)).ToArray());
    }

    [Fact]
    public async Task ParagraphWithNumberingIdZero_IsNotAListItem()
    {
        var body = PX(R("Not a list item."), "ListParagraph", Num(0)) + Item("Real item", 1);

        var model = await ModelOf(Build(body));

        Assert.Contains(model.Blocks, b => b is ParagraphBlock { Text: "Not a list item." });
        Assert.Contains(model.Blocks, b => b is ListBlock { Items: ["Real item"] });
    }

    [Fact]
    public async Task BlockLocations_StillPointIntoTheRenderedText()
    {
        var body = P("Title", "Heading1") + P("Body text here.");

        var model = await ModelOf(Build(body));
        var text = await TextOf(Build(body));

        var paragraph = model.Blocks.OfType<ParagraphBlock>().Single();
        Assert.Equal("Body text here.", text[paragraph.Location!.CharStart..paragraph.Location.CharEnd]);
    }

    private static int CountOf(string text, string value)
    {
        var count = 0;
        for (var i = text.IndexOf(value, StringComparison.Ordinal); i >= 0; i = text.IndexOf(value, i + value.Length, StringComparison.Ordinal))
        {
            count++;
        }

        return count;
    }
}
