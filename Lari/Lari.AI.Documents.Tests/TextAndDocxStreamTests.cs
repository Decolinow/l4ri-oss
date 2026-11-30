using System.Text;
using Lari.AI.Core.Documents.Domain;
using Xunit;
using static Lari.AI.Documents.Tests.Fixtures.DocxFixture;

namespace Lari.AI.Documents.Tests;

/// <summary>The text and Word parsers: case-insensitive extensions, stream ownership and non-seekable input.</summary>
public sealed class TextAndDocxStreamTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A stream that reads but cannot seek.</summary>
    private sealed class ForwardOnlyStream(byte[] bytes) : Stream
    {
        private readonly MemoryStream _inner = new(bytes);
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Theory]
    [InlineData(".txt")]
    [InlineData(".TXT")]
    [InlineData(".md")]
    [InlineData(".MD")]
    [InlineData(".Markdown")]
    public void TextParser_AcceptsTheExtensionsInAnyCase(string extension)
        => Assert.True(new TextParser().CanParse(extension));

    [Fact]
    public void TextParser_RefusesOtherExtensions()
        => Assert.False(new TextParser().CanParse(".pdf"));

    [Fact]
    public async Task TextParser_AnUpperCaseMarkdownFileIsReadAsMarkdown()
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes("# Title\n\nBody."));

        var model = await new TextParser().ParseStructuredAsync(stream, "README.MD", Ct);

        Assert.IsType<HeadingBlock>(model.Blocks[0]);
    }

    [Fact]
    public async Task TextParser_LeavesTheCallersStreamOpen()
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes("hello"));

        await new TextParser().ParseAsync(stream, "a.txt", Ct);

        Assert.True(stream.CanRead);
        stream.Position = 0;
        Assert.Equal('h', stream.ReadByte());
    }

    [Fact]
    public async Task DocxParser_ReadsAStreamThatCannotSeek()
    {
        using var stream = new ForwardOnlyStream(Build(P("Hello from a socket.")));

        var content = await new DocxParser().ParseAsync(stream, "a.docx", Ct);

        Assert.Contains("Hello from a socket.", content.Text);
    }
}
