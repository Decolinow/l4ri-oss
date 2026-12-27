using System.Text;
using Lari.AI.Documents.Chunking;
using Xunit;

namespace Lari.AI.Documents.Tests;

/// <summary>A Markdown table that is cut into several chunks repeats its header row and separator in every part.</summary>
public sealed class TableSplitHeaderTests
{
    private static string Table(int rows)
    {
        var table = new StringBuilder("| Name | Days |\n| --- | --- |\n");
        for (var index = 0; index < rows; index++)
        {
            table.Append($"| Employee {index:D3} | {index % 30} |\n");
        }

        return table.ToString().TrimEnd();
    }

    [Fact]
    public async Task EveryPartOfASplitTable_StartsWithTheHeaderAndStaysWithinTheBudget()
    {
        var chunks = (await new MarkdownAwareChunker().ChunkAsync(Table(60), 40, 0, TestContext.Current.CancellationToken)).ToList();

        Assert.True(chunks.Count > 2);
        Assert.All(chunks, chunk =>
        {
            Assert.StartsWith("| Name | Days |\n| --- | --- |\n", chunk.Content, StringComparison.Ordinal);
            Assert.True(chunk.TokenCount <= 40, $"{chunk.TokenCount} tokens");
        });
        var rows = chunks.SelectMany(chunk => chunk.Content.Split('\n')).Where(line => line.StartsWith("| Employee", StringComparison.Ordinal)).ToList();
        Assert.Equal(60, rows.Count);
        Assert.Equal(60, rows.Distinct().Count());
    }

    [Fact]
    public async Task ATableThatFitsOnePart_AndOrdinaryText_AreNotChanged()
    {
        var small = Table(2);
        var chunks = (await new MarkdownAwareChunker().ChunkAsync(small, 200, 0, TestContext.Current.CancellationToken)).ToList();
        Assert.Equal(small, Assert.Single(chunks).Content);

        var prose = string.Join(" ", Enumerable.Repeat("plain words without a table", 40));
        var parts = (await new MarkdownAwareChunker().ChunkAsync(prose, 40, 0, TestContext.Current.CancellationToken)).ToList();
        Assert.All(parts, part => Assert.DoesNotContain("|", part.Content, StringComparison.Ordinal));
    }
}
