using Lari.AI.Core.Documents.Domain;
using Xunit;

namespace Lari.AI.Core.Tests.Documents.Domain;

public class DocumentModelTests
{
    [Fact]
    public void DocumentModel_WithNoBlocks_HasEmptyBlockList()
    {
        var model = new DocumentModel([]);

        Assert.Empty(model.Blocks);
        Assert.Null(model.Attachments);
        Assert.Null(model.Metadata);
    }

    [Fact]
    public void DocumentModel_PreservesBlockOrder()
    {
        var heading = new HeadingBlock(1, "Introduction");
        var paragraph = new ParagraphBlock("Our pricing starts at $10/mo.");
        var model = new DocumentModel([heading, paragraph]);

        Assert.Equal([heading, paragraph], model.Blocks);
    }

    [Fact]
    public void HeadingBlock_RecordEquality_ComparesByValue()
    {
        var a = new HeadingBlock(2, "Pricing");
        var b = new HeadingBlock(2, "Pricing");

        Assert.Equal(a, b);
    }

    [Fact]
    public void TableBlock_PreservesHeadersAndRows()
    {
        var table = new TableBlock(
            ["Name", "Price"],
            [["Basic", "$10"], ["Pro", "$25"]]);

        Assert.Equal(["Name", "Price"], table.Headers);
        Assert.Equal(2, table.Rows.Count);
        Assert.Equal(["Pro", "$25"], table.Rows[1]);
    }

    [Fact]
    public void ListBlock_TracksOrderedFlag()
    {
        var ordered = new ListBlock(true, ["first", "second"]);
        var unordered = new ListBlock(false, ["a", "b"]);

        Assert.True(ordered.IsOrdered);
        Assert.False(unordered.IsOrdered);
    }

    [Fact]
    public void Block_Subtypes_AreDistinguishableByType()
    {
        Block[] blocks =
        [
            new HeadingBlock(1, "H"),
            new ParagraphBlock("P"),
            new TableBlock([], []),
            new ListBlock(false, []),
            new ImageBlock("img", "image/png", "AA=="),
            new CodeBlock("csharp", "var x = 1;"),
            new QuoteBlock("Q")
        ];

        Assert.Equal(7, blocks.Select(b => b.GetType()).Distinct().Count());
    }
}
