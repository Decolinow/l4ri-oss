using Lari.AI.Core.Documents.Domain;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Documents.Chunking;
using Xunit;

namespace Lari.AI.Documents.Tests.Utilities.Domain;

/// <summary>
/// Text produced by the document module uses LF on every platform, and the chunker splits paragraphs on a blank line
/// whether the input uses LF or CRLF, so chunking does not depend on the operating system.
/// </summary>
public sealed class LineBreakTests
{
    private const string Lf = "First paragraph of the text.\n\nSecond paragraph of the text.\n\nThird paragraph of the text.";

    [Fact]
    public async Task Chunker_SplitsParagraphsOnLfAndCrlfBlankLinesTheSame()
    {
        var ct = TestContext.Current.CancellationToken;
        var chunker = new MarkdownAwareChunker();
        var crlf = Lf.Replace("\n", "\r\n", StringComparison.Ordinal);

        var fromLf = (await chunker.ChunkAsync(Lf, maxTokensPerChunk: 10, cancellationToken: ct)).ToArray();
        var fromCrlf = (await chunker.ChunkAsync(crlf, maxTokensPerChunk: 10, cancellationToken: ct)).ToArray();

        Assert.Equal(3, fromLf.Length);
        Assert.Equal(fromLf.Select(chunk => chunk.Content), fromCrlf.Select(chunk => chunk.Content));
    }

    [Theory]
    [InlineData("\n\n")]
    [InlineData("\r\n\r\n")]
    [InlineData("\r\n\n")]
    [InlineData("\n\r\n")]
    public async Task Chunker_ReportsTheCharacterRangeOfEachParagraphInTheOriginalText(string blankLine)
    {
        var ct = TestContext.Current.CancellationToken;
        var text = string.Join(blankLine, "Alpha paragraph here.", "Beta paragraph here.", "Gamma paragraph here.");

        var chunks = (await new MarkdownAwareChunker().ChunkAsync(text, maxTokensPerChunk: 6, cancellationToken: ct)).ToArray();

        Assert.Equal(3, chunks.Length);
        foreach (var chunk in chunks)
        {
            var start = Convert.ToInt32(chunk.Metadata![RagMetadataKeys.CharStart], System.Globalization.CultureInfo.InvariantCulture);
            var end = Convert.ToInt32(chunk.Metadata[RagMetadataKeys.CharEnd], System.Globalization.CultureInfo.InvariantCulture);
            Assert.Equal(chunk.Content, text[start..end]);
        }
    }

    [Fact]
    public async Task Chunker_KeepsASingleLineBreakInsideAParagraph()
    {
        var ct = TestContext.Current.CancellationToken;
        var text = "line one\r\nline two\r\n\r\nnext paragraph";

        var chunks = (await new MarkdownAwareChunker().ChunkAsync(text, maxTokensPerChunk: 8, cancellationToken: ct)).ToArray();

        Assert.Equal(2, chunks.Length);
        Assert.StartsWith("line one", chunks[0].Content, StringComparison.Ordinal);
        Assert.Contains("line two", chunks[0].Content, StringComparison.Ordinal);
    }

    [Fact]
    public void RenderedMarkdown_UsesLfOnly()
    {
        var model = new DocumentModel(
        [
            new HeadingBlock(1, "Title"),
            new ParagraphBlock("Body text."),
            new TableBlock(["A", "B"], [["1", "2"]]),
            new ListBlock(false, ["one", "two"]),
            new CodeBlock("cs", "var x = 1;"),
            new QuoteBlock("quoted"),
        ]);

        var text = ToMarkdownVisitor.Visit(model);

        Assert.DoesNotContain('\r', text);
        Assert.Contains("| A | B |\n| --- | --- |\n| 1 | 2 |\n", text, StringComparison.Ordinal);
    }

    [Fact]
    public void ChunkedStructuredBlocks_UseLfOnly()
    {
        var model = new DocumentModel(
        [
            new TableBlock(["A", "B"], [["1", "2"], ["3", "4"]]),
            new ListBlock(true, ["one", "two"]),
        ]);

        var chunks = new MarkdownAwareChunker().ChunkDocument(model, maxTokensPerChunk: 200);

        Assert.NotEmpty(chunks);
        Assert.All(chunks, chunk => Assert.DoesNotContain('\r', chunk.Content));
    }

    [Fact]
    public async Task ParsedMarkdownCodeBlock_UsesLfOnly()
    {
        var parser = new TextParser();
        await using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes("```cs\nvar a = 1;\nvar b = 2;\n```\n"));

        var content = await parser.ParseAsync(stream, "code.md", TestContext.Current.CancellationToken);

        Assert.DoesNotContain('\r', content.Text);
    }
}
