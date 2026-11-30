using Lari.AI.Core.Documents.Domain;
using Lari.AI.Documents.Chunking;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;
using Xunit;

namespace Lari.AI.Documents.Tests;

/// <summary>
/// Defects the real-world parsing fixtures (scripts/real-tests, suite rag-docs) found: sibling headings that start below
/// level 1, table rows cut in the middle by the token budget, and PDF tables next to prose lines.
/// </summary>
public sealed class DocumentStructureTests
{
    [Fact]
    public async Task SectionPath_SiblingHeadingsOfADocumentThatStartsAtLevelTwo_AreNotNested()
    {
        const string text = "## Section 1\n\nFirst text.\n\n## Section 2\n\nSecond text.\n\n### Part\n\nThird text.\n\n## Section 3\n\nLast text.";

        var chunks = (await new MarkdownAwareChunker().ChunkAsync(text, 500, 0, TestContext.Current.CancellationToken)).ToList();

        var paths = chunks.Select(chunk => (string)chunk.Metadata!["sectionPath"]).ToList();
        Assert.Equal(["Section 1", "Section 2", "Section 2 > Part", "Section 3"], paths);
    }

    [Fact]
    public async Task SectionPath_AHeadingOfAShallowerLevelClosesTheDeeperOnes()
    {
        const string text = "# A\n\nx\n\n### Deep\n\ny\n\n## B\n\nz";

        var chunks = (await new MarkdownAwareChunker().ChunkAsync(text, 500, 0, TestContext.Current.CancellationToken)).ToList();

        Assert.Equal(["A", "A > Deep", "A > B"], chunks.Select(chunk => (string)chunk.Metadata!["sectionPath"]).ToList());
    }

    [Fact]
    public async Task Chunk_ATableLongerThanTheBudget_IsSplitBetweenRowsNotInsideOne()
    {
        var rows = Enumerable.Range(1, 60).Select(i => $"| ZN-{i:000} | 1,204.10 | 2,985.30 | 5,129.00 | 9,318.40 |").ToList();
        var text = "| Zone | Q1 | Q2 | Q3 | Total |\n| --- | --- | --- | --- | --- |\n" + string.Join('\n', rows);

        var chunks = (await new MarkdownAwareChunker().ChunkAsync(text, 100, 0, TestContext.Current.CancellationToken)).ToList();

        Assert.True(chunks.Count > 3);
        foreach (var row in rows)
        {
            Assert.Contains(chunks, chunk => chunk.Content.Contains(row, StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task Chunk_AParagraphWithoutLineBreaks_StillSplitsAtWhitespace()
    {
        var text = string.Join(' ', Enumerable.Repeat("alpha", 400));

        var chunks = (await new MarkdownAwareChunker().ChunkAsync(text, 50, 0, TestContext.Current.CancellationToken)).ToList();

        Assert.All(chunks, chunk => Assert.True(chunk.Content.Split(' ').All(word => word == "alpha")));
    }

    private static byte[] ProseAndTablePdf()
    {
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        var page = builder.AddPage(PageSize.A4);
        page.AddText("Intro: the ferry service runs five routes", 11, new PdfPoint(50, 780), font);
        double[] columns = [50, 150, 250, 350];
        string[][] rows =
        [
            ["Route", "Departs", "Seats", "Fare"],
            ["R-12", "06:15", "120", "18.50"],
            ["R-47", "09:05", "80", "22.75"],
            ["R-51", "11:20", "96", "15.00"],
        ];
        for (var r = 0; r < rows.Length; r++)
        {
            for (var c = 0; c < columns.Length; c++)
            {
                page.AddText(rows[r][c], 11, new PdfPoint(columns[c], 740 - r * 18), font);
            }
        }

        page.AddText("Closing note: the ticket office code is FT-2288", 11, new PdfPoint(50, 650), font);
        return builder.Build();
    }

    [Fact]
    public async Task Pdf_ATableBetweenTwoProseLines_IsReadAsATableInPlace()
    {
        using var stream = new MemoryStream(ProseAndTablePdf());

        var model = await new PdfParser().ParseStructuredAsync(stream, "ferry.pdf", TestContext.Current.CancellationToken);

        var kinds = model.Blocks.Select(block => block.GetType().Name).ToList();
        Assert.Equal(["ParagraphBlock", "TableBlock", "ParagraphBlock"], kinds);
        var table = Assert.IsType<TableBlock>(model.Blocks[1]);
        Assert.Equal(["Route", "Departs", "Seats", "Fare"], table.Headers);
        Assert.Equal(3, table.Rows.Count);
        Assert.Equal(["R-47", "09:05", "80", "22.75"], table.Rows[1]);
        Assert.StartsWith("Intro:", ((ParagraphBlock)model.Blocks[0]).Text);
        Assert.StartsWith("Closing note:", ((ParagraphBlock)model.Blocks[2]).Text);
    }
}
