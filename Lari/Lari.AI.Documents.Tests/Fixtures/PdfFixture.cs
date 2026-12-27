using System.Text;
using Xunit;

namespace Lari.AI.Documents.Tests.Fixtures;

/// <summary>Builds small PDFs from raw objects: positioned text lines, and the extra objects a test needs (outline, links, form).</summary>
internal static class PdfFixture
{
    public sealed record Line(float X, float Y, string Text, float Size = 12, bool Bold = false);

    public sealed class PageSpec
    {
        public Line[] Lines { get; init; } = [];

        /// <summary>Extra entries of the page dictionary, for example <c>/Annots [14 0 R]</c>.</summary>
        public string Extra { get; init; } = "";

        /// <summary>Extra entries of the resource dictionary of the page, for example <c>/XObject &lt;&lt; /Im0 7 0 R &gt;&gt;</c>.</summary>
        public string Resources { get; init; } = "";

        /// <summary>Operators added to the content stream after the text lines.</summary>
        public string Content { get; init; } = "";
    }

    private const int FixedObjects = 4;

    /// <summary>The object number of the <paramref name="index"/>-th extra object (0-based) of a document with that many pages.</summary>
    public static int ExtraObject(int pageCount, int index) => FixedObjects + 2 * pageCount + 1 + index;

    public static int PageObject(int pageIndex) => FixedObjects + 1 + 2 * pageIndex;

    public static byte[] Build(PageSpec[] pages, string[]? extraObjects = null, string catalogExtra = "", string? info = null)
    {
        var objects = new List<string>
        {
            $"<< /Type /Catalog /Pages 2 0 R {catalogExtra} >>",
            $"<< /Type /Pages /Kids [{string.Join(" ", pages.Select((_, i) => $"{PageObject(i)} 0 R"))}] /Count {pages.Length} >>",
            "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>",
            "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica-Bold /Encoding /WinAnsiEncoding >>"
        };

        for (var i = 0; i < pages.Length; i++)
        {
            var content = new StringBuilder();
            foreach (var line in pages[i].Lines)
            {
                content.Append($"BT /{(line.Bold ? "F2" : "F1")} {line.Size.ToString(System.Globalization.CultureInfo.InvariantCulture)} Tf {line.X.ToString(System.Globalization.CultureInfo.InvariantCulture)} {line.Y.ToString(System.Globalization.CultureInfo.InvariantCulture)} Td ({Escape(line.Text)}) Tj ET\n");
            }

            content.Append(pages[i].Content);
            objects.Add($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Contents {PageObject(i) + 1} 0 R /Resources << /Font << /F1 3 0 R /F2 4 0 R >> {pages[i].Resources} >> {pages[i].Extra} >>");
            objects.Add($"<< /Length {Encoding.Latin1.GetByteCount(content.ToString())} >>\nstream\n{content}endstream");
        }

        objects.AddRange(extraObjects ?? []);
        if (info is not null) objects.Add(info);

        var pdf = new StringBuilder("%PDF-1.4\n");
        var offsets = new List<int> { 0 };
        for (var i = 0; i < objects.Count; i++)
        {
            offsets.Add(Encoding.Latin1.GetByteCount(pdf.ToString()));
            pdf.Append($"{i + 1} 0 obj\n{objects[i]}\nendobj\n");
        }

        var xref = Encoding.Latin1.GetByteCount(pdf.ToString());
        pdf.Append($"xref\n0 {objects.Count + 1}\n0000000000 65535 f \n");
        for (var i = 1; i < offsets.Count; i++) pdf.Append($"{offsets[i]:D10} 00000 n \n");
        var infoRef = info is null ? "" : $" /Info {objects.Count} 0 R";
        pdf.Append($"trailer\n<< /Size {objects.Count + 1} /Root 1 0 R{infoRef} >>\nstartxref\n{xref}\n%%EOF\n");
        return Encoding.Latin1.GetBytes(pdf.ToString());
    }

    public static PageSpec Page(params Line[] lines) => new() { Lines = lines };

    /// <summary>A page of lines of body text, top to bottom, starting at y = 700 and 20 points apart.</summary>
    public static PageSpec TextPage(params string[] lines)
        => new() { Lines = lines.Select((text, i) => new Line(72, 700 - 20 * i, text)).ToArray() };

    private static string Escape(string text) => text.Replace("\\", "\\\\").Replace("(", "\\(").Replace(")", "\\)");

    public static async Task<Lari.AI.Core.Documents.Domain.DocumentModel> ModelOf(byte[] pdf, PdfParseOptions? options = null)
    {
        await using var stream = new MemoryStream(pdf);
        return await new PdfParser(options).ParseStructuredAsync(stream, "fixture.pdf", TestContext.Current.CancellationToken);
    }

    public static async Task<string> TextOf(byte[] pdf, PdfParseOptions? options = null)
    {
        await using var stream = new MemoryStream(pdf);
        return (await new PdfParser(options).ParseAsync(stream, "fixture.pdf", TestContext.Current.CancellationToken)).Text;
    }
}
