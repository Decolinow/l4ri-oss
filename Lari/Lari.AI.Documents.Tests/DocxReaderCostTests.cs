using DocumentFormat.OpenXml.Packaging;
using Lari.AI.Core.Documents.Domain;
using Lari.AI.Documents.Tests.Fixtures;
using Xunit;
using static Lari.AI.Documents.Tests.Fixtures.DocxFixture;

namespace Lari.AI.Documents.Tests;

/// <summary>The cost of long runs of paragraphs and list items, and cancellation while the body is read.</summary>
public sealed class DocxReaderCostTests
{
    [Fact]
    public async Task ALongRunOfParagraphs_IsOneBlock_AndIsNotRecopiedForEachParagraph()
    {
        var line = new string('x', 100);
        var docx = Build(string.Concat(Enumerable.Repeat(P(line), 5_000)));

        var (model, allocated) = await Measure(docx);

        var paragraph = Assert.IsType<ParagraphBlock>(Assert.Single(model.Blocks));
        Assert.Equal(5_000 * 101 - 1, paragraph.Text.Length);
        Assert.True(allocated < 400_000_000, $"allocated {allocated:N0} bytes");
    }

    [Fact]
    public async Task ALongList_IsOneBlock_AndIsNotRecopiedForEachItem()
    {
        var docx = Build(string.Concat(Enumerable.Repeat(Item("item", 2), 20_000)));

        var (model, allocated) = await Measure(docx);

        var list = Assert.IsType<ListBlock>(Assert.Single(model.Blocks));
        Assert.Equal(20_000, list.Items.Count);
        Assert.Equal(20_000, list.Levels!.Count);
        Assert.True(allocated < 600_000_000, $"allocated {allocated:N0} bytes");
    }

    [Fact]
    public void CancellingWhileTheBodyIsRead_StopsBeforeTheNextElement()
    {
        using var stream = new MemoryStream(Build(string.Concat(Enumerable.Repeat(P("text"), 100))));
        using var package = WordprocessingDocument.Open(stream, false);
        using var cancellation = new CancellationTokenSource();
        var read = 0;
        var reader = new DocxReader(package.MainDocumentPart!, new DocxParseOptions(), cancellation.Token)
        {
            ElementRead = () => { if (++read == 10) cancellation.Cancel(); }
        };

        Assert.Throws<OperationCanceledException>(() => reader.Read());
        Assert.Equal(10, read);
    }

    private static async Task<(DocumentModel Model, long Allocated)> Measure(byte[] docx)
    {
        using var stream = new MemoryStream(docx);
        var before = GC.GetAllocatedBytesForCurrentThread();
        var parsing = new DocxParser().ParseStructuredAsync(stream, "fixture.docx", TestContext.Current.CancellationToken);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        return (await parsing, allocated);
    }
}
