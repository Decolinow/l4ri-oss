using Lari.AI.Core.Documents.Domain;
using Lari.AI.Documents.Chunking;
using Lari.AI.Documents.Tests.Fixtures;
using Xunit;
using static Lari.AI.Documents.Tests.Fixtures.DocxFixture;

namespace Lari.AI.Documents.Tests;

/// <summary>Bulleted and numbered lists of a Word document: kind, nesting level and numbering.</summary>
public sealed class DocxListTests
{
    [Fact]
    public async Task BulletedAndNumberedListsKeepTheirKind()
    {
        var body = P("Intro.") + Item("Wear goggles", 1) + Item("Wear gloves", 1) +
            P("Procedure:") + Item("Close the valve", 2) + Item("Purge the line", 2);

        var text = await TextOf(Build(body));

        Assert.Contains("- Wear goggles\n- Wear gloves\n", text);
        Assert.Contains("1. Close the valve\n2. Purge the line\n", text);
    }

    [Fact]
    public async Task NestedLevels_AreIndented()
    {
        var body = Item("Safety", 1) + Item("Eye protection", 1, 1) + Item("Goggles", 1, 2) + Item("Hand protection", 1, 1) + Item("Training", 1);

        var model = await ModelOf(Build(body));
        var text = await TextOf(Build(body));

        Assert.Equal("- Safety\n  - Eye protection\n    - Goggles\n  - Hand protection\n- Training\n\n", text);
        var list = Assert.IsType<ListBlock>(Assert.Single(model.Blocks));
        Assert.Equal([0, 1, 2, 1, 0], list.Levels);
    }

    [Fact]
    public async Task NestedNumberedLevels_RestartUnderEachParent()
    {
        var body = Item("First", 2) + Item("a", 2, 1) + Item("b", 2, 1) + Item("Second", 2) + Item("c", 2, 1);

        var text = await TextOf(Build(body));

        Assert.Equal("1. First\n  1. a\n  2. b\n2. Second\n  1. c\n\n", text);
    }

    [Fact]
    public async Task ABulletListFollowedByANumberedList_AreTwoLists()
    {
        var model = await ModelOf(Build(Item("bullet", 1) + Item("one", 2) + Item("two", 2)));

        var lists = model.Blocks.OfType<ListBlock>().ToList();
        Assert.Equal(2, lists.Count);
        Assert.False(lists[0].IsOrdered);
        Assert.True(lists[1].IsOrdered);
        Assert.Equal(["one", "two"], lists[1].Items);
    }

    [Fact]
    public async Task ANumberedListThatContinuesAfterAParagraph_KeepsCounting()
    {
        var body = Item("Clause one", 2) + Item("Clause two", 2) + P("An explanatory paragraph.") + Item("Clause three", 2);

        var text = await TextOf(Build(body));

        Assert.Contains("1. Clause one\n2. Clause two\n", text);
        Assert.Contains("3. Clause three\n", text);
    }

    [Fact]
    public async Task ANumberedListThatStartsAtFive_StartsAtFive()
    {
        var text = await TextOf(Build(Item("Fifth", 4) + Item("Sixth", 4)));

        Assert.Equal("5. Fifth\n6. Sixth\n\n", text);
    }

    [Fact]
    public async Task ANewNumberingInstance_StartsAgain()
    {
        var text = await TextOf(Build(Item("A1", 2) + Item("A2", 2) + P("Break.") + Item("B1", 5)));

        Assert.Contains("1. A1\n2. A2\n", text);
        Assert.Contains("1. B1\n", text);
    }

    [Fact]
    public async Task NumberingAppliedByTheStyle_IsRead()
    {
        var styles = $"<w:styles {Ns}>" +
            "<w:style w:type=\"paragraph\" w:styleId=\"ListNumber\"><w:name w:val=\"List Number\"/><w:pPr><w:numPr><w:numId w:val=\"2\"/></w:numPr></w:pPr></w:style>" +
            "<w:style w:type=\"paragraph\" w:styleId=\"ListNumber2\"><w:name w:val=\"List Number 2\"/><w:basedOn w:val=\"ListNumber\"/></w:style>" +
            "</w:styles>";
        var body = P("Step one", "ListNumber") + P("Step two", "ListNumber2");

        var text = await TextOf(Build(body, new Parts { StylesXml = styles }));

        Assert.Equal("1. Step one\n2. Step two\n\n", text);
    }

    [Fact]
    public async Task AnUnresolvableNumberingId_FallsBackToABullet()
    {
        var text = await TextOf(Build(Item("Orphan item", 77)));

        Assert.Equal("- Orphan item\n\n", text);
    }

    [Fact]
    public async Task ListsWithoutLevels_RenderAsBefore()
    {
        var model = new DocumentModel([new ListBlock(true, ["a", "b"]), new ListBlock(false, ["c"])]);

        Assert.Equal("1. a\n2. b\n\n- c\n\n", ToMarkdownVisitor.Visit(model));
    }

    [Fact]
    public void TheChunkerRendersLevelsAndStartNumbersLikeTheVisitor()
    {
        var list = new ListBlock(true, ["x", "y"]) { Levels = [0, 1], StartAt = 3 };

        var chunks = new MarkdownAwareChunker().ChunkDocument(new DocumentModel([list]), maxTokensPerChunk: 100);

        Assert.Equal("3. x\n  1. y\n", Assert.Single(chunks).Content);
    }
}
