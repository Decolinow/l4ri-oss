using System.Text;
using Lari.AI.Core.Documents.Domain;
using Lari.AI.Documents;
using Xunit;

namespace Lari.AI.Documents.Tests.Utilities.Domain;

public sealed class PdfParserTests
{
    [Fact]
    public async Task ParseStructuredAsync_ExtractsTextAndPageMetadata()
    {
        var parser = new PdfParser();
        await using var stream = new MemoryStream(CreatePdf("Hello PdfPig"));

        var result = await parser.ParseStructuredAsync(
            stream,
            "hello.pdf",
            TestContext.Current.CancellationToken);

        Assert.Equal(1, result.Metadata!["pages"]);
        Assert.Contains(
            result.Blocks,
            block => block is ParagraphBlock paragraph
                && paragraph.Text.Contains("Hello PdfPig", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ParseAsync_ProducesMarkdownTextWithoutPdfDependencyInOutput()
    {
        var parser = new PdfParser();
        await using var stream = new MemoryStream(CreatePdf("Text for RAG"));

        var result = await parser.ParseAsync(
            stream,
            "rag.pdf",
            TestContext.Current.CancellationToken);

        Assert.Contains("Text for RAG", result.Text, StringComparison.Ordinal);
        Assert.Equal("1", result.Metadata!["pages"]?.ToString());
    }

    [Fact]
    public async Task ParseAsync_ALongPage_ReadsTopToBottom()
    {
        var parser = new PdfParser();
        // The lines are drawn from the bottom of the page up: the file order is not the reading order.
        await using var stream = new MemoryStream(CreatePdf(
            ("Third line closes the paragraph of this page", 680, 12),
            ("First line opens the page", 720, 12),
            ("Second line goes on", 700, 12)));

        var result = await parser.ParseAsync(stream, "lines.pdf", TestContext.Current.CancellationToken);

        var first = result.Text.IndexOf("First line", StringComparison.Ordinal);
        var second = result.Text.IndexOf("Second line", StringComparison.Ordinal);
        var third = result.Text.IndexOf("Third line", StringComparison.Ordinal);
        Assert.True(first >= 0 && first < second && second < third, result.Text);
    }

    [Fact]
    public async Task ParseStructuredAsync_AHeadingAboveABody_KeepsTheHeadingFirst()
    {
        var parser = new PdfParser();
        await using var stream = new MemoryStream(CreatePdf(
            ("Body text under the heading", 650, 12),
            ("Body text continues here", 635, 12),
            ("Chapter One", 700, 24)));

        var result = await parser.ParseStructuredAsync(stream, "heading.pdf", TestContext.Current.CancellationToken);

        Assert.IsType<HeadingBlock>(result.Blocks[0]);
        Assert.Equal("Chapter One", ((HeadingBlock)result.Blocks[0]).Text);
        var body = Assert.IsType<ParagraphBlock>(result.Blocks[1]);
        Assert.StartsWith("Body text under the heading", body.Text, StringComparison.Ordinal);
    }

    private static byte[] CreatePdf(string text) => CreatePdf((text, 720, 18));

    private static byte[] CreatePdf(params (string Text, int Y, int FontSize)[] lines)
    {
        var content = string.Join(
            "\n",
            lines.Select(line => $"BT\n/F1 {line.FontSize} Tf\n72 {line.Y} Td\n({line.Text}) Tj\nET"));
        var objects = new[]
        {
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Contents 4 0 R /Resources << /Font << /F1 5 0 R >> >> >>",
            $"<< /Length {Encoding.ASCII.GetByteCount(content)} >>\nstream\n{content}\nendstream",
            "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>"
        };

        var pdf = new StringBuilder("%PDF-1.4\n");
        var offsets = new List<int> { 0 };
        for (var i = 0; i < objects.Length; i++)
        {
            offsets.Add(Encoding.ASCII.GetByteCount(pdf.ToString()));
            pdf.Append($"{i + 1} 0 obj\n{objects[i]}\nendobj\n");
        }

        var xrefOffset = Encoding.ASCII.GetByteCount(pdf.ToString());
        pdf.Append($"xref\n0 {objects.Length + 1}\n0000000000 65535 f \n");
        for (var i = 1; i < offsets.Count; i++)
        {
            pdf.Append($"{offsets[i]:D10} 00000 n \n");
        }

        pdf.Append($"trailer\n<< /Size {objects.Length + 1} /Root 1 0 R >>\nstartxref\n{xrefOffset}\n%%EOF\n");
        return Encoding.ASCII.GetBytes(pdf.ToString());
    }
}
