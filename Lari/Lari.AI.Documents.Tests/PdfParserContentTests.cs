using Lari.AI.Core.Documents.Domain;
using Xunit;
using static Lari.AI.Documents.Tests.Fixtures.PdfFixture;

namespace Lari.AI.Documents.Tests;

/// <summary>PDF content beyond the plain text layer: properties, outline, links, forms, hyphenation, repeated lines, annotations.</summary>
public sealed class PdfParserContentTests
{
    [Fact]
    public async Task DocumentInformation_IsReturnedAsMetadata_NextToThePageCount()
    {
        var pdf = Build(
            [TextPage("Body text.")],
            info: "<< /Title (Harbour Handbook) /Author (Ana Lima) /Subject (Operations) /Keywords (port, pilots) /Creator (Writer) /Producer (Engine 1) /CreationDate (D:20260502101500Z) /ModDate (D:20260601) >>");

        var model = await ModelOf(pdf);

        Assert.Equal(1, model.Metadata!["pages"]);
        Assert.Equal("Harbour Handbook", model.Metadata["title"]);
        Assert.Equal("Ana Lima", model.Metadata["author"]);
        Assert.Equal("Operations", model.Metadata["subject"]);
        Assert.Equal("port, pilots", model.Metadata["keywords"]);
        Assert.Equal("Writer", model.Metadata["creator"]);
        Assert.Equal("Engine 1", model.Metadata["producer"]);
        Assert.Equal("2026-05-02T10:15:00", model.Metadata["created"]);
        Assert.Equal("2026-06-01", model.Metadata["modified"]);
    }

    [Fact]
    public async Task ADocumentWithoutInformation_KeepsOnlyThePageCount()
    {
        var model = await ModelOf(Build([TextPage("Body text.")]));

        Assert.Equal(["pages"], model.Metadata!.Keys);
    }

    [Fact]
    public async Task WordsSplitWithAHyphenAtTheEndOfALine_AreJoined_ButCodesAndNamesAreNot()
    {
        var pdf = Build([TextPage(
            "The harbour authority publishes conti-",
            "nuation notes for every pilot. See ISO-",
            "27001 and the Anglo-",
            "Saxon laws. Read the docu-",
            "mentation.")]);

        var text = await TextOf(pdf);

        Assert.Contains("publishes continuation notes", text);
        Assert.Contains("See ISO- 27001", text);
        Assert.Contains("the Anglo- Saxon laws", text);
        Assert.Contains("Read the documentation.", text);
    }

    [Fact]
    public async Task OutlineEntries_BecomeHeadingsOfTheirLevel_EvenInBodySize()
    {
        var pdf = Build(
            [TextPage("Overview", "Body of the overview."), TextPage("Details", "More details here.", "Overview")],
            extraObjects:
            [
                "<< /Type /Outlines /First 10 0 R /Last 10 0 R /Count 2 >>",
                "<< /Title (Overview) /Parent 9 0 R /First 11 0 R /Last 11 0 R /Count 1 /Dest [5 0 R /Fit] >>",
                "<< /Title (Details) /Parent 10 0 R /Dest [7 0 R /Fit] >>"
            ],
            catalogExtra: "/Outlines 9 0 R");

        var model = await ModelOf(pdf);

        Assert.Equal(
            [(1, "Overview", 1), (2, "Details", 2)],
            model.Blocks.OfType<HeadingBlock>().Select(h => (h.Level, h.Text, h.Location!.Page!.Value)).ToArray());
        // The same words later on another page are body text: an outline entry is used once, on its own page.
        Assert.Contains(model.Blocks, b => b is ParagraphBlock p && p.Text.EndsWith("Overview", StringComparison.Ordinal));
    }

    [Fact]
    public async Task LinkAnnotations_BecomeMarkdownLinks_InTextAndInTables()
    {
        var page = new PageSpec
        {
            Lines =
            [
                new Line(72, 700, "Visit"),
                new Line(200, 700, "the portal"),
                new Line(72, 600, "Code"), new Line(200, 600, "Spec"),
                new Line(72, 580, "A-1"), new Line(200, 580, "alpha"),
                new Line(72, 560, "B-2"), new Line(200, 560, "beta")
            ],
            Extra = "/Annots [7 0 R 8 0 R]"
        };
        var pdf = Build(
            [page],
            extraObjects:
            [
                "<< /Type /Annot /Subtype /Link /Rect [195 690 300 720] /Border [0 0 0] /A << /S /URI /URI (https://example.org/portal) >> >>",
                "<< /Type /Annot /Subtype /Link /Rect [195 555 260 590] /Border [0 0 0] /A << /S /URI /URI (https://example.org/spec) >> >>"
            ]);

        var model = await ModelOf(pdf);

        Assert.Contains(model.Blocks, b => b is ParagraphBlock { Text: "Visit [the portal](https://example.org/portal)" });
        var table = Assert.Single(model.Blocks.OfType<TableBlock>());
        Assert.Equal(["Code", "Spec"], table.Headers);
        Assert.Equal(["A-1", "[alpha](https://example.org/spec)"], table.Rows[0]);
        Assert.Equal(["B-2", "[beta](https://example.org/spec)"], table.Rows[1]);
    }

    [Fact]
    public async Task FilledFormFields_AreReadUnderAFormFieldsHeading()
    {
        var page = new PageSpec { Lines = [new Line(72, 700, "Application form")], Extra = "/Annots [7 0 R 8 0 R 9 0 R]" };
        var pdf = Build(
            [page],
            extraObjects:
            [
                "<< /Type /Annot /Subtype /Widget /FT /Tx /T (client) /TU (Client name) /V (Acme Harbour Ltd) /Rect [72 600 300 620] /P 5 0 R >>",
                "<< /Type /Annot /Subtype /Widget /FT /Tx /T (empty) /V () /Rect [72 560 300 580] /P 5 0 R >>",
                "<< /Type /Annot /Subtype /Widget /FT /Btn /T (insured) /V /Yes /AS /Yes /Rect [72 520 90 540] /P 5 0 R >>"
            ],
            catalogExtra: "/AcroForm << /Fields [7 0 R 8 0 R 9 0 R] >>");

        var text = await TextOf(pdf);

        Assert.Contains("# Form fields\n- Client name: Acme Harbour Ltd\n- insured: checked\n", text);
        Assert.DoesNotContain("empty:", text);
    }

    private static PageSpec WithHeaderAndFooter(int number, params string[] body) => new()
    {
        Lines =
        [
            new Line(72, 760, "Quarterly Review Q3"),
            .. body.Select((text, i) => new Line(72, 700 - 20 * i, text)),
            new Line(72, 30, $"Page {number} of 4")
        ]
    };

    [Fact]
    public async Task RepeatedHeadersAndFooters_AreKeptByDefault_AndRemovedOnRequest()
    {
        var pdf = Build([
            WithHeaderAndFooter(1, "Alpha findings."),
            WithHeaderAndFooter(2, "Bravo findings."),
            WithHeaderAndFooter(3, "Charlie findings."),
            WithHeaderAndFooter(4, "Delta findings.")]);

        var kept = await TextOf(pdf);
        var removed = await TextOf(pdf, new PdfParseOptions { RemoveRepeatedHeadersAndFooters = true });

        Assert.Equal(4, kept.Split("Quarterly Review Q3").Length - 1);
        Assert.Contains("Page 3 of 4", kept);
        Assert.DoesNotContain("Quarterly Review", removed);
        Assert.DoesNotContain("Page ", removed);
        foreach (var word in new[] { "Alpha", "Bravo", "Charlie", "Delta" })
        {
            Assert.Contains($"{word} findings.", removed);
        }
    }

    [Fact]
    public async Task ALineThatRepeatsOnFewPagesOrIsTooShortADocument_IsNotRemoved()
    {
        var twoPages = Build([WithHeaderAndFooter(1, "One."), WithHeaderAndFooter(2, "Two.")]);
        var fourPages = Build([
            WithHeaderAndFooter(1, "One."),
            Page(new Line(72, 760, "A different top line"), new Line(72, 700, "Two.")),
            Page(new Line(72, 760, "Another top line"), new Line(72, 700, "Three.")),
            Page(new Line(72, 760, "Quarterly Review Q3"), new Line(72, 700, "Four."))]);
        var options = new PdfParseOptions { RemoveRepeatedHeadersAndFooters = true };

        Assert.Contains("Quarterly Review Q3", await TextOf(twoPages, options));
        Assert.Contains("Quarterly Review Q3", await TextOf(fourPages, options));
    }

    [Fact]
    public async Task AnnotationNotes_AreOffByDefault_AndListedWithTheirPageOnRequest()
    {
        var pdf = Build(
            [new PageSpec { Lines = [new Line(72, 700, "Body text.")], Extra = "/Annots [7 0 R 8 0 R]" }],
            extraObjects:
            [
                "<< /Type /Annot /Subtype /Text /Contents (Check the figure ANN-4410) /Rect [300 700 320 720] >>",
                "<< /Type /Annot /Subtype /Link /Contents (not a note) /Rect [72 690 120 710] /A << /S /URI /URI (https://example.org/x) >> >>"
            ]);

        var byDefault = await TextOf(pdf);
        var withNotes = await TextOf(pdf, new PdfParseOptions { IncludeAnnotations = true });

        Assert.DoesNotContain("ANN-4410", byDefault);
        Assert.Contains("# Annotations\n- Page 1: Check the figure ANN-4410\n", withNotes);
        Assert.DoesNotContain("not a note", withNotes);
    }

    [Fact]
    public async Task TheExistingBehaviour_StaysTheSame_ForAPlainPage()
    {
        var model = await ModelOf(Build([TextPage("Hello PdfPig")]));

        var paragraph = Assert.IsType<ParagraphBlock>(Assert.Single(model.Blocks));
        Assert.Equal("Hello PdfPig", paragraph.Text);
        Assert.Equal(1, paragraph.Location!.Page);
    }
}
