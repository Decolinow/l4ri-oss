using Lari.AI.Core.Documents.Domain;
using Lari.AI.Documents.Tests.Fixtures;
using Xunit;
using static Lari.AI.Documents.Tests.Fixtures.PdfFixture;

namespace Lari.AI.Documents.Tests;

/// <summary>The reading order of a page with two columns, the limits of the PDF reader and the thread it reads on.</summary>
public sealed class PdfParserLayoutAndLimitsTests
{
    [Fact]
    public async Task APageWithTwoColumns_IsReadOneColumnAtATime_BetweenTheFullWidthLines()
    {
        string[] left = ["The harbour opens at six", "and pilots board the ships", "outside the breakwater where", "the water is deep enough for", "vessels of any draught to", "wait for their turn."];
        string[] right = ["Tugs are booked a day", "in advance through the office,", "which also keeps the list of", "berths that are free, and", "cranes that can be used on", "each of the quays."];
        var lines = new List<Line> { new(72, 740, "A title that runs across the whole width of this two column page", 10) };
        for (var i = 0; i < left.Length; i++)
        {
            lines.Add(new Line(72, 700 - 14 * i, left[i], 10));
            lines.Add(new Line(330, 700 - 14 * i, right[i], 10));
        }

        lines.Add(new Line(72, 600, "A closing line that also runs across the whole width of this page", 10));

        var text = await TextOf(Build([Page([.. lines])]));

        Assert.Contains(string.Join(' ', left.Concat(right)), text);
        Assert.True(text.IndexOf("A title", StringComparison.Ordinal) < text.IndexOf("The harbour", StringComparison.Ordinal));
        Assert.True(text.IndexOf("A closing", StringComparison.Ordinal) > text.IndexOf("quays.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ATableOfShortCells_IsNotReadAsColumns()
    {
        var lines = new List<Line>();
        for (var i = 0; i < 6; i++)
        {
            lines.Add(new Line(72, 700 - 20 * i, $"K{i}"));
            lines.Add(new Line(330, 700 - 20 * i, $"V{i}"));
        }

        var model = await ModelOf(Build([Page([.. lines])]));

        var table = Assert.IsType<TableBlock>(Assert.Single(model.Blocks));
        Assert.Equal(["K0", "V0"], table.Headers);
    }

    [Fact]
    public async Task PagesPastTheLimit_AreNotRead_AndTheTextSaysSo()
    {
        var pdf = Build([TextPage("first page"), TextPage("second page"), TextPage("third page")]);

        var model = await ModelOf(pdf, new PdfParseOptions { MaxPages = 2 });
        var text = await TextOf(pdf, new PdfParseOptions { MaxPages = 2 });

        Assert.Contains("second page", text);
        Assert.DoesNotContain("third page", text);
        Assert.Contains("[PDF truncated: only the first 2 of 3 pages are indexed.]", text);
        Assert.Equal(3, model.Metadata!["pages"]);
    }

    [Fact]
    public async Task ImagesPastTheCountLimit_AreLeftOut_AndTheTextSaysSo()
    {
        var pdf = WithImages(3);

        var model = await ModelOf(pdf, new PdfParseOptions { MaxImages = 2 });

        Assert.Equal(2, model.Attachments!.Count);
        Assert.Equal(2, model.Blocks.OfType<ImageBlock>().Count());
        Assert.Contains("[Images truncated: only the first 2 images of the PDF were kept.]", await TextOf(pdf, new PdfParseOptions { MaxImages = 2 }));
    }

    [Fact]
    public async Task ImagesPastTheByteLimit_AreLeftOut_AndTheTextSaysSo()
    {
        var pdf = WithImages(3);
        var size = Convert.FromBase64String((await ModelOf(pdf)).Attachments![0].DataBase64).Length;
        var options = new PdfParseOptions { MaxImageBytes = size * 2 };

        Assert.Equal(2, (await ModelOf(pdf, options)).Attachments!.Count);
        Assert.Contains("[Images truncated: only the first 2 images of the PDF were kept.]", await TextOf(pdf, options));
        Assert.DoesNotContain("truncated", await TextOf(pdf));
    }

    [Fact]
    public async Task TheDocumentIsNotReadOnTheThreadOfTheCaller()
    {
        var stream = new ReadingThreadStream(Build([TextPage("Body text.")]));
        Task<DocumentModel>? parsing = null;
        var caller = new Thread(() => parsing = new PdfParser().ParseStructuredAsync(stream, "fixture.pdf", TestContext.Current.CancellationToken));
        caller.Start();
        caller.Join();
        await parsing!;

        Assert.NotEmpty(stream.Threads);
        Assert.DoesNotContain(caller.ManagedThreadId, stream.Threads);
    }

    [Fact]
    public async Task ARequestBody_WhichOnlyAllowsAsynchronousReads_CanBeParsed()
    {
        await using var body = new AsyncOnlyStream(Build([TextPage("Body text.")]));

        var content = await new PdfParser().ParseAsync(body, "fixture.pdf", TestContext.Current.CancellationToken);

        Assert.Contains("Body text.", content.Text);
    }

    private static byte[] WithImages(int count)
    {
        var image = "<< /Type /XObject /Subtype /Image /Width 1 /Height 1 /ColorSpace /DeviceGray /BitsPerComponent 8 /Length 1 >>\nstream\nA\nendstream";
        var page = new PageSpec
        {
            Lines = [new Line(72, 700, "Pictures")],
            Resources = $"/XObject << /Im0 {ExtraObject(1, 0)} 0 R >>",
            Content = string.Concat(Enumerable.Range(0, count).Select(i => $"q 10 0 0 10 {72 + 20 * i} 100 cm /Im0 Do Q\n"))
        };
        return Build([page], extraObjects: [image]);
    }

    private sealed class ReadingThreadStream(byte[] data) : MemoryStream(data)
    {
        public HashSet<int> Threads { get; } = [];

        public override int Read(byte[] buffer, int offset, int count)
        {
            Threads.Add(Environment.CurrentManagedThreadId);
            return base.Read(buffer, offset, count);
        }

        public override int Read(Span<byte> buffer)
        {
            Threads.Add(Environment.CurrentManagedThreadId);
            return base.Read(buffer);
        }

        public override int ReadByte()
        {
            Threads.Add(Environment.CurrentManagedThreadId);
            return base.ReadByte();
        }
    }

    private sealed class AsyncOnlyStream(byte[] data) : Stream
    {
        private readonly MemoryStream _data = new(data);

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new InvalidOperationException("Synchronous reads are not allowed.");
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => _data.ReadAsync(buffer, cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() { }
    }
}
