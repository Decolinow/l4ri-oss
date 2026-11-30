using Lari.AI.Core.Documents.Domain;
using Lari.AI.Documents.Chunking;
using Lari.AI.Documents.Tests.Fixtures;
using Xunit;
using static Lari.AI.Documents.Tests.Fixtures.DocxFixture;

namespace Lari.AI.Documents.Tests;

/// <summary>Footnotes, endnotes, headers and footers: text outside the body stream that must stay retrievable.</summary>
public sealed class DocxNotesHeadersFootersTests
{
    private static Parts WithNotes() => new()
    {
        FootnotesXml = FootnotesPart(Footnote(2, "Source: internal memo 14/2019, retention code ZK-7710."), Footnote(5, "Second note FN-0002.")),
        EndnotesXml = EndnotesPart(Endnote(3, "Endnote text EN-9001."))
    };

    private static string Endnote(int id, string text) => Footnote(id, text, endnote: true);

    [Fact]
    public async Task FootnoteText_IsExtractedUnderAFootnotesHeading_WithAMarkerAtTheReference()
    {
        var body = P("Orchard Archive", "Heading1") +
            PX(R("Scanned deeds are kept for 40 years.") + FootnoteRef(2) + R(" Then they move.")) +
            P("Later section", "Heading1") + PX(R("More text.") + FootnoteRef(5));

        var text = await TextOf(Build(body, WithNotes()));

        Assert.Contains("Scanned deeds are kept for 40 years.[^1] Then they move.", text);
        Assert.Contains("More text.[^2]", text);
        Assert.Contains("# Footnotes\n[^1]: Source: internal memo 14/2019, retention code ZK-7710.\n\n[^2]: Second note FN-0002.", text);
        Assert.True(text.IndexOf("# Footnotes", StringComparison.Ordinal) > text.IndexOf("More text.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task EndnotesGetTheirOwnSection_AndSeparatorsAndUnreferencedNotesAreIgnored()
    {
        var body = PX(R("Claim.") + EndnoteRef(3) + R(" No note here.") + FootnoteRef(99));

        var text = await TextOf(Build(body, WithNotes()));

        Assert.Contains("Claim.[^e1]", text);
        Assert.Contains("# Endnotes\n[^e1]: Endnote text EN-9001.", text);
        Assert.DoesNotContain("# Footnotes", text);
        Assert.DoesNotContain("ZK-7710", text);
        Assert.DoesNotContain("[^2]", text);
    }

    [Fact]
    public async Task NoteSection_StartsAFreshSectionPath_SoItIsNotFiledUnderTheLastChapter()
    {
        var body = P("Handbook", "Heading1") + P("Chapter 1", "Heading2") +
            PX(R("Fact with a note.") + FootnoteRef(2));

        var model = await ModelOf(Build(body, WithNotes()));
        var chunks = new MarkdownAwareChunker().ChunkDocument(model, maxTokensPerChunk: 200);

        var noteChunk = Assert.Single(chunks, c => c.Content.Contains("ZK-7710", StringComparison.Ordinal));
        Assert.Equal("Footnotes", noteChunk.Metadata!["sectionPath"]);
        var bodyChunk = Assert.Single(chunks, c => c.Content.Contains("Fact with a note.", StringComparison.Ordinal));
        Assert.Equal("Handbook > Chapter 1", bodyChunk.Metadata!["sectionPath"]);
    }

    [Fact]
    public async Task NoteWithAHyperlink_UsesTheRelationshipsOfTheNotesPart()
    {
        // A footnote keeps its own hyperlink relationships; a relationship id of the main part must not be used for it.
        var note = "<w:footnote w:id=\"2\"><w:p><w:r><w:footnoteRef/></w:r>" + R(" See ") + "<w:hyperlink r:anchor=\"bm\">" + R("the bookmark") + "</w:hyperlink></w:p></w:footnote>";
        var body = PX(R("Text") + FootnoteRef(2));

        var text = await TextOf(Build(body, new Parts { FootnotesXml = FootnotesPart(note) }));

        Assert.Contains("[^1]: See the bookmark", text);
    }

    [Fact]
    public async Task HeadersAndFooters_AreReadOnceUnderAHeading_WithPageNumbersDropped()
    {
        var field = "<w:r><w:fldChar w:fldCharType=\"begin\"/></w:r><w:r><w:instrText> PAGE </w:instrText></w:r><w:r><w:fldChar w:fldCharType=\"separate\"/></w:r><w:r><w:t>3</w:t></w:r><w:r><w:fldChar w:fldCharType=\"end\"/></w:r>";
        var parts = new Parts
        {
            HeaderXml = P("Orchard Archive internal HDR-90210"),
            ExtraHeaders = [P("Orchard Archive internal HDR-90210"), P("Appendix header HDR-APX")],
            FooterXml = PX(R("Contract C-2231 ") + R("page ") + field)
        };

        var text = await TextOf(Build(P("Body text."), parts));

        Assert.Contains("# Headers and footers", text);
        Assert.Equal(1, Count(text, "HDR-90210"));
        Assert.Contains("[Header] Appendix header HDR-APX", text);
        Assert.Contains("[Footer] Contract C-2231 page", text);
        Assert.DoesNotContain("page 3", text);
        Assert.True(text.IndexOf("# Headers and footers", StringComparison.Ordinal) > text.IndexOf("Body text.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task FooterThatHoldsOnlyAPageNumber_AddsNothing()
    {
        var field = "<w:fldSimple w:instr=\" PAGE \"><w:r><w:t>4</w:t></w:r></w:fldSimple>";
        var parts = new Parts { FooterXml = PX(R("Page ") + field + R(" of ") + "<w:fldSimple w:instr=\" NUMPAGES \"><w:r><w:t>9</w:t></w:r></w:fldSimple>") };

        var text = await TextOf(Build(P("Body text."), parts));

        Assert.DoesNotContain("Headers and footers", text);
        Assert.Equal("Body text.\n\n", text);
    }

    [Fact]
    public async Task HeaderWithALayoutTableAndATextBox_IsFlattened()
    {
        var header = Table(Row(Cell("Acme Harbour Ltd"), Cell("Rua do Porto 12"), Cell("VAT PT500100200"))) +
            PX(TextBox(P("Confidential BOX-77")));

        var text = await TextOf(Build(P("Body."), new Parts { HeaderXml = header }));

        Assert.Contains("[Header] Acme Harbour Ltd / Rua do Porto 12 / VAT PT500100200 [Text box] Confidential BOX-77", text);
    }

    [Fact]
    public async Task HeadersAndFooters_CanBeTurnedOff_NotesStayOn()
    {
        var parts = new Parts
        {
            HeaderXml = P("Header HDR-1"), FooterXml = P("Footer FTR-1"),
            FootnotesXml = FootnotesPart(Footnote(2, "Note NT-1"))
        };
        var body = PX(R("Body") + FootnoteRef(2));

        var text = await TextOf(Build(body, parts), new DocxParseOptions { IncludeHeadersAndFooters = false });

        Assert.DoesNotContain("HDR-1", text);
        Assert.DoesNotContain("FTR-1", text);
        Assert.Contains("Note NT-1", text);
    }

    [Fact]
    public async Task DocumentWithoutNotesOrHeaders_IsUnchanged()
    {
        var text = await TextOf(Build(P("Title", "Heading1") + P("Body.")));

        Assert.Equal("# Title\nBody.\n\n", text);
    }

    [Fact]
    public async Task NoteAndHeaderBlocks_HaveLocationsInsideTheRenderedText()
    {
        var body = PX(R("Body.") + FootnoteRef(2));
        var docx = Build(body, new Parts { FootnotesXml = WithNotes().FootnotesXml, HeaderXml = P("Header HDR-3") });

        var model = await ModelOf(docx);
        var text = await TextOf(docx);

        foreach (var block in model.Blocks.OfType<ParagraphBlock>())
        {
            Assert.Equal(block.Text, text[block.Location!.CharStart..block.Location.CharEnd]);
        }
    }

    private static int Count(string text, string value)
    {
        var count = 0;
        for (var i = text.IndexOf(value, StringComparison.Ordinal); i >= 0; i = text.IndexOf(value, i + value.Length, StringComparison.Ordinal))
        {
            count++;
        }

        return count;
    }
}
