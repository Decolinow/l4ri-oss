using Lari.AI.Core.Documents.Domain;
using Lari.AI.Documents;
using Xunit;

namespace Lari.AI.Documents.Tests.Utilities.Domain;

public class ToMarkdownVisitorTests
{
    [Fact]
    public void EmptyDocument_ReturnsEmptyString()
    {
        var result = ToMarkdownVisitor.Visit(new DocumentModel([]));
        Assert.Equal(string.Empty, result);
    }

    [Fact]
    public void HeadingBlock_ProducesCorrectMarkdown()
    {
        var model = new DocumentModel([new HeadingBlock(1, "Intro")]);
        var result = ToMarkdownVisitor.Visit(model);
        Assert.Contains("# Intro", result);
    }

    [Fact]
    public void HeadingBlock_Level2_ProducesDoubleHash()
    {
        var model = new DocumentModel([new HeadingBlock(2, "Subsection")]);
        var result = ToMarkdownVisitor.Visit(model);
        Assert.Contains("## Subsection", result);
    }

    [Fact]
    public void TableBlock_ProducesPipeTable()
    {
        var model = new DocumentModel([
            new TableBlock(["A", "B"], [["1", "2"]])
        ]);
        var result = ToMarkdownVisitor.Visit(model);

        Assert.Contains("| A | B |", result);
        Assert.Contains("| --- | --- |", result);
        Assert.Contains("| 1 | 2 |", result);
    }

    [Fact]
    public void ListBlock_Unordered_ProducesHyphenItems()
    {
        var model = new DocumentModel([
            new ListBlock(false, ["a", "b"])
        ]);
        var result = ToMarkdownVisitor.Visit(model);

        Assert.Contains("- a", result);
        Assert.Contains("- b", result);
    }

    [Fact]
    public void ListBlock_Ordered_ProducesNumberedItems()
    {
        var model = new DocumentModel([
            new ListBlock(true, ["first", "second"])
        ]);
        var result = ToMarkdownVisitor.Visit(model);

        Assert.Contains("1. first", result);
        Assert.Contains("2. second", result);
    }

    [Fact]
    public void CodeBlock_ProducesFencedCode()
    {
        var model = new DocumentModel([
            new CodeBlock("csharp", "var x = 1;")
        ]);
        var result = ToMarkdownVisitor.Visit(model);

        Assert.Contains("```csharp", result);
        Assert.Contains("var x = 1;", result);
    }

    [Fact]
    public void QuoteBlock_ProducesBlockquote()
    {
        var model = new DocumentModel([
            new QuoteBlock("To be or not to be.")
        ]);
        var result = ToMarkdownVisitor.Visit(model);

        Assert.Contains("> To be or not to be.", result);
    }

    [Fact]
    public void ImageBlock_ProducesDataUri()
    {
        var model = new DocumentModel([
            new ImageBlock("img1", "image/png", "iVBORw0KGgo=")
        ]);
        var result = ToMarkdownVisitor.Visit(model);

        Assert.Contains("![img1](data:image/png;base64,iVBORw0KGgo=)", result);
    }

    [Fact]
    public void MixedBlocks_AreSerializedInOrder()
    {
        var model = new DocumentModel([
            new HeadingBlock(1, "Title"),
            new ParagraphBlock("Some text."),
            new CodeBlock("json", "{\"key\": \"value\"}")
        ]);
        var result = ToMarkdownVisitor.Visit(model);

        Assert.Contains("# Title", result);
        Assert.Contains("Some text.", result);
        Assert.Contains("```json", result);
    }
}
