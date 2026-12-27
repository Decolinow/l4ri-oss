using Lari.AI.Documents.Chunking;
using Xunit;

namespace Lari.AI.Documents.Tests;

/// <summary>The configured overlap is applied to chunks packed with room for it, and never across a section heading.</summary>
public sealed class MarkdownChunkerOverlapTests
{
    private static string Paragraph(string word, int count) => string.Join(' ', Enumerable.Repeat(word, count));

    [Fact]
    public async Task EveryChunkAfterTheFirstStartsWithTheTailOfThePreviousOneAndStaysInTheBudget()
    {
        // Paragraphs of 15 tokens each against a budget of 40: without room reserved for the overlap the chunks were full and got none.
        var text = string.Join("\n\n", Enumerable.Range(0, 8).Select(i => Paragraph($"p{i}xx", 12)));

        var chunks = (await new MarkdownAwareChunker().ChunkAsync(text, 40, 8, TestContext.Current.CancellationToken)).ToList();

        Assert.True(chunks.Count > 2);
        for (var index = 1; index < chunks.Count; index++)
        {
            var previousWords = chunks[index - 1].Content.Split(' ', '\n');
            Assert.StartsWith(previousWords[^1], chunks[index].Content, StringComparison.Ordinal);
            Assert.True(chunks[index].TokenCount <= 40, $"{chunks[index].TokenCount} tokens");
        }
    }

    [Fact]
    public async Task ASectionHeadingStartsItsChunkWithoutTheOverlapOfThePreviousSection()
    {
        var text = "# One\n\n" + Paragraph("alpha", 10) + "\n\n# Two\n\n" + Paragraph("omega", 10);

        var chunks = (await new MarkdownAwareChunker().ChunkAsync(text, 40, 8, TestContext.Current.CancellationToken)).ToList();

        var second = Assert.Single(chunks, chunk => chunk.Content.Contains("omega", StringComparison.Ordinal));
        Assert.StartsWith("# Two", second.Content, StringComparison.Ordinal);
        Assert.DoesNotContain("alpha", second.Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WithoutOverlapThePackingIsUnchanged()
    {
        var text = string.Join("\n\n", Enumerable.Range(0, 4).Select(i => Paragraph($"w{i}xxx", 12)));

        var chunks = (await new MarkdownAwareChunker().ChunkAsync(text, 40, 0, TestContext.Current.CancellationToken)).ToList();

        Assert.Equal(2, chunks.Count);
    }
}
