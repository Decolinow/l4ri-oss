using Lari.AI.Core.Documents.Domain;
using Lari.AI.Documents.Chunking;
using Xunit;

namespace Lari.AI.Documents.Tests.Utilities.Domain;

public class MarkdownAwareChunkerTests
{
    [Fact]
    public void ChunkDocument_SimpleParagraphs_ProducesChunks()
    {
        var chunker = new MarkdownAwareChunker();
        var doc = new DocumentModel(
            new List<Block>
            {
                new ParagraphBlock("This is the first paragraph of the document."),
                new ParagraphBlock("This is the second paragraph with more content.")
            });

        var chunks = chunker.ChunkDocument(doc, maxTokensPerChunk: 100);

        Assert.NotEmpty(chunks);
    }

    [Fact]
    public void ChunkDocument_WithHeadings_IncludesSectionPathMetadata()
    {
        var chunker = new MarkdownAwareChunker();
        var doc = new DocumentModel(
            new List<Block>
            {
                new HeadingBlock(1, "Introduction"),
                new ParagraphBlock("Welcome to this document."),
                new HeadingBlock(2, "Details"),
                new ParagraphBlock("Here are the details.")
            });

        var chunks = chunker.ChunkDocument(doc, maxTokensPerChunk: 100);

        Assert.NotEmpty(chunks);
        var detailChunk = chunks.FirstOrDefault(c =>
            c.Metadata != null &&
            c.Metadata.TryGetValue("sectionPath", out var path) &&
            path is string s && s.Contains("Details"));
        Assert.NotNull(detailChunk);
    }

    [Fact]
    public void ChunkDocument_AtomicTable_NotSplitAcrossChunks()
    {
        var chunker = new MarkdownAwareChunker();
        var doc = new DocumentModel(
            new List<Block>
            {
                new ParagraphBlock("Before the table."),
                new TableBlock(
                    new[] { "Col1", "Col2" },
                    new List<IReadOnlyList<string>>
                    {
                        new[] { "A", "B" },
                        new[] { "C", "D" }
                    }),
                new ParagraphBlock("After the table.")
            });

        var chunks = chunker.ChunkDocument(doc, maxTokensPerChunk: 10);

        var tableChunk = chunks.First(c => c.Content.Contains("Col1"));
        Assert.Contains("B", tableChunk.Content);
        Assert.Contains("D", tableChunk.Content);
    }

    [Fact]
    public void ChunkDocument_AtomicList_NotSplitAcrossChunks()
    {
        var chunker = new MarkdownAwareChunker();
        var doc = new DocumentModel(
            new List<Block>
            {
                new ParagraphBlock("Intro paragraph."),
                new ListBlock(false, new[] { "Item one", "Item two", "Item three" })
            });

        var chunks = chunker.ChunkDocument(doc, maxTokensPerChunk: 10);

        var listChunk = chunks.First(c => c.Content.Contains("Item one"));
        Assert.Contains("Item three", listChunk.Content);
    }

    [Fact]
    public void ChunkDocument_IncludesBlockTypeMetadata()
    {
        var chunker = new MarkdownAwareChunker();
        var doc = new DocumentModel(
            new List<Block>
            {
                new ParagraphBlock("Text here."),
                new CodeBlock("csharp", "var x = 1;")
            });

        var chunks = chunker.ChunkDocument(doc, maxTokensPerChunk: 100);

        var codeChunk = chunks.First(c => c.Content.Contains("var x = 1"));
        Assert.NotNull(codeChunk.Metadata);
        Assert.True(codeChunk.Metadata!.ContainsKey("blockTypes"));
    }
}
