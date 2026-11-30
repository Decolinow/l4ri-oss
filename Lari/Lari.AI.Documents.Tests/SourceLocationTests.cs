using System.Text;
using Lari.AI.Core.Documents.Domain;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Documents.Chunking;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;
using Xunit;

namespace Lari.AI.Documents.Tests;

/// <summary>
/// Source locations: the parsers record the page and the character range of each block, and the chunker
/// carries them into the chunk metadata. The tests do not depend on the platform line break or on the chunk count.
/// </summary>
public sealed class SourceLocationTests
{
    private static byte[] BuildPdf(params string?[] pageLines)
    {
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        foreach (var lines in pageLines)
        {
            var page = builder.AddPage(PageSize.A4);
            if (lines is null)
            {
                continue; // a blank page
            }

            var y = 760.0;
            foreach (var line in lines.Split('|'))
            {
                page.AddText(line, 12, new PdfPoint(50, y), font);
                y -= 24;
            }
        }

        return builder.Build();
    }

    private static async Task<(DocumentModel Model, DocumentContent Content)> ParsePdfAsync(byte[] bytes)
    {
        var parser = new PdfParser();
        using var structured = new MemoryStream(bytes);
        var model = await parser.ParseStructuredAsync(structured, "doc.pdf", TestContext.Current.CancellationToken);
        using var plain = new MemoryStream(bytes);
        var content = await parser.ParseAsync(plain, "doc.pdf", TestContext.Current.CancellationToken);
        return (model, content);
    }

    private static int Int(TextChunk chunk, string key) => Convert.ToInt32(chunk.Metadata![key]);

    [Fact]
    public async Task Pdf_BlocksAndPageSpans_NameTheSourcePageAndTheirRangeInTheExtractedText()
    {
        var (model, content) = await ParsePdfAsync(BuildPdf("alphaone|alphatwo", "betaone|betatwo", "gammaone|gammatwo"));

        var paragraphs = model.Blocks.OfType<ParagraphBlock>().ToList();
        Assert.Equal([1, 2, 3], paragraphs.Select(block => block.Location!.Page!.Value));
        foreach (var paragraph in paragraphs)
        {
            var location = paragraph.Location!;
            Assert.Equal(paragraph.Text, content.Text[location.CharStart..location.CharEnd]);
        }

        Assert.NotNull(content.PageSpans);
        Assert.Equal([1, 2, 3], content.PageSpans!.Select(span => span.Page!.Value));
        Assert.Equal(0, content.PageSpans[0].CharStart);
        Assert.Equal(content.Text.Length, content.PageSpans[^1].CharEnd);
        foreach (var span in content.PageSpans)
        {
            var slice = content.Text[span.CharStart..span.CharEnd];
            var marker = span.Page switch { 1 => "alpha", 2 => "beta", _ => "gamma" };
            Assert.Contains(marker, slice);
            Assert.DoesNotContain(marker == "alpha" ? "beta" : "alpha", slice);
        }
    }

    [Fact]
    public async Task Pdf_ABlankPage_DoesNotShiftThePageNumbers()
    {
        var (_, content) = await ParsePdfAsync(BuildPdf("firstpage", null, "thirdpage"));

        var spans = content.PageSpans!;
        Assert.Equal([1, 3], spans.Select(span => span.Page!.Value));
        var third = spans[1];
        Assert.Contains("thirdpage", content.Text[third.CharStart..third.CharEnd]);
    }

    [Fact]
    public async Task Pdf_AChunkSpanningTwoPagesReportsBoth_AndAChunkInsideOnePageReportsEqualValues()
    {
        var (model, _) = await ParsePdfAsync(BuildPdf("alphaone|alphatwo", "betaone|betatwo", "gammaone|gammatwo"));
        var chunker = new MarkdownAwareChunker();

        var all = chunker.ChunkDocument(model, maxTokensPerChunk: 500);
        var whole = Assert.Single(all);
        Assert.Equal(1, Int(whole, RagMetadataKeys.PageStart));
        Assert.Equal(3, Int(whole, RagMetadataKeys.PageEnd));

        // Each paragraph is a few tokens: this budget fits two paragraphs in a chunk but not three.
        var tokensOfOne = (int)Math.Ceiling("alphaone alphatwo".Length / 4.0);
        var pairs = chunker.ChunkDocument(model, maxTokensPerChunk: tokensOfOne * 2 + 1);
        Assert.Equal(2, pairs.Count);
        Assert.Equal((1, 2), (Int(pairs[0], RagMetadataKeys.PageStart), Int(pairs[0], RagMetadataKeys.PageEnd)));
        Assert.Equal((3, 3), (Int(pairs[1], RagMetadataKeys.PageStart), Int(pairs[1], RagMetadataKeys.PageEnd)));

        var singles = chunker.ChunkDocument(model, maxTokensPerChunk: tokensOfOne);
        Assert.Equal(3, singles.Count);
        Assert.All(singles, chunk => Assert.Equal(Int(chunk, RagMetadataKeys.PageStart), Int(chunk, RagMetadataKeys.PageEnd)));
        Assert.Equal([1, 2, 3], singles.Select(chunk => Int(chunk, RagMetadataKeys.PageStart)));
    }

    [Fact]
    public async Task Pdf_ChunkCharacterRange_CoversTheChunkText()
    {
        var (model, content) = await ParsePdfAsync(BuildPdf("alphaone|alphatwo", "betaone|betatwo", "gammaone|gammatwo"));

        var chunks = new MarkdownAwareChunker().ChunkDocument(model, maxTokensPerChunk: 500);

        foreach (var chunk in chunks)
        {
            var range = content.Text[Int(chunk, RagMetadataKeys.CharStart)..Int(chunk, RagMetadataKeys.CharEnd)];
            foreach (var word in chunk.Content.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            {
                Assert.Contains(word, range);
            }
        }
    }

    [Fact]
    public async Task Markdown_HasCharacterRangesAndNoPageKeys()
    {
        const string markdown = "# Title\n\nFirst paragraph here.\n\nSecond paragraph here.\n";
        var parser = new TextParser();
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(markdown));

        var model = await parser.ParseStructuredAsync(stream, "doc.md", TestContext.Current.CancellationToken);

        Assert.All(model.Blocks, block => Assert.Null(block.Location!.Page));
        var chunks = new MarkdownAwareChunker().ChunkDocument(model, maxTokensPerChunk: 500);
        var chunk = Assert.Single(chunks);
        Assert.False(chunk.Metadata!.ContainsKey(RagMetadataKeys.PageStart));
        Assert.False(chunk.Metadata.ContainsKey(RagMetadataKeys.PageEnd));
        Assert.True(chunk.Metadata.ContainsKey(RagMetadataKeys.CharStart));
        Assert.True(chunk.Metadata.ContainsKey(RagMetadataKeys.CharEnd));
        // The existing keys are untouched.
        Assert.Equal("Title", chunk.Metadata["sectionPath"]);
        Assert.True(chunk.Metadata.ContainsKey("blockTypes"));
    }

    [Fact]
    public async Task PlainText_ChunkAsync_ReportsCharacterRangesIntoTheInputAndNoPages()
    {
        const string text = "  First paragraph of the text.\n\nSecond paragraph of the text.\n\n\n\nThird paragraph of the text.  ";

        // 8 tokens fit one 28-character paragraph, not two: one chunk per paragraph.
        var chunks = (await new MarkdownAwareChunker().ChunkAsync(text, maxTokensPerChunk: 8, cancellationToken: TestContext.Current.CancellationToken)).ToList();

        Assert.Equal(3, chunks.Count);
        foreach (var chunk in chunks)
        {
            Assert.Equal(chunk.Content, text[Int(chunk, RagMetadataKeys.CharStart)..Int(chunk, RagMetadataKeys.CharEnd)]);
            Assert.False(chunk.Metadata!.ContainsKey(RagMetadataKeys.PageStart));
        }
    }

    [Fact]
    public async Task PlainText_AMergedChunk_RangeCoversEveryParagraphItContains()
    {
        const string text = "Alpha paragraph.\n\nBeta paragraph.\n\nGamma paragraph.";

        var chunk = Assert.Single(await new MarkdownAwareChunker().ChunkAsync(text, 500, cancellationToken: TestContext.Current.CancellationToken));

        var range = text[Int(chunk, RagMetadataKeys.CharStart)..Int(chunk, RagMetadataKeys.CharEnd)];
        Assert.Equal(text, range);
    }

    [Fact]
    public async Task APartOfAnOversizedParagraph_HasItsOwnMetadataAndExactRange()
    {
        var text = string.Join(' ', Enumerable.Range(0, 40).Select(index => $"word{index}"));

        // 10 tokens is 40 characters: the single paragraph is split into several parts.
        var chunks = (await new MarkdownAwareChunker().ChunkAsync(text, 10, cancellationToken: TestContext.Current.CancellationToken)).ToList();

        Assert.True(chunks.Count > 2);
        Assert.Equal(chunks.Count, chunks.Select(chunk => chunk.Metadata).Distinct().Count());
        foreach (var chunk in chunks)
        {
            Assert.Equal(chunk.Content, text[Int(chunk, RagMetadataKeys.CharStart)..Int(chunk, RagMetadataKeys.CharEnd)]);
        }

        Assert.True(Int(chunks[1], RagMetadataKeys.CharStart) >= Int(chunks[0], RagMetadataKeys.CharEnd));
    }

    [Fact]
    public void TheChunkLocationReader_ParsesNumbersFromAnyStoreRepresentation_AndYieldsNothingForOldMetadata()
    {
        var stored = new Dictionary<string, object>
        {
            [RagMetadataKeys.PageStart] = 3L,
            [RagMetadataKeys.PageEnd] = "4",
            [RagMetadataKeys.CharStart] = System.Text.Json.JsonDocument.Parse("12").RootElement,
            [RagMetadataKeys.CharEnd] = 20,
        };

        var location = RagChunkLocation.FromMetadata(stored);

        Assert.Equal("3-4", location.PageLabel);
        Assert.Equal(12, location.CharStart);
        Assert.Equal(20, location.CharEnd);
        Assert.True(RagChunkLocation.FromMetadata(new Dictionary<string, object> { ["sectionPath"] = "A" }).IsEmpty);
        Assert.Null(RagChunkLocation.FromMetadata(null).PageLabel);
        Assert.Equal("5", new RagChunkLocation(5, 5, null, null).PageLabel);
    }
}
