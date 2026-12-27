using System.IO.Compression;
using Lari.AI.Core.Documents.Domain;
using Lari.AI.Core.Documents.Ports;
using Xunit;

namespace Lari.AI.Documents.Tests;

public class DefaultDocumentContentExtractorErrorTests
{
    private static DefaultDocumentContentExtractor CreateExtractor(DocumentParserFactory? factory = null)
        => new(new DocumentParsingProvider(factory ?? new DocumentParserFactory()));

    [Theory]
    [InlineData("broken.docx")]
    [InlineData("broken.xlsx")]
    [InlineData("broken.xls")]
    [InlineData("broken.pdf")]
    public async Task ExtractAsync_WhenTheBytesAreNotAnOfficeOrPdfFile_ThrowsInvalidDataException(string fileName)
    {
        using var stream = new MemoryStream("this is not a document"u8.ToArray());

        var exception = await Assert.ThrowsAsync<InvalidDataException>(() => CreateExtractor().ExtractAsync(
            stream, fileName, null, TestContext.Current.CancellationToken));

        Assert.False(string.IsNullOrWhiteSpace(exception.Message));
    }

    [Theory]
    [InlineData("locked.docx")]
    [InlineData("locked.xlsx")]
    [InlineData("locked.pptx")]
    public async Task ExtractAsync_WhenTheOfficeFileIsACompoundFile_SaysItNeedsAPassword(string fileName)
    {
        using var stream = new MemoryStream([0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1, 0, 0, 0, 0]);

        var exception = await Assert.ThrowsAsync<InvalidDataException>(() => CreateExtractor().ExtractAsync(
            stream, fileName, null, TestContext.Current.CancellationToken));

        Assert.Contains("password", exception.Message);
    }

    [Fact]
    public async Task ExtractAsync_WhenThePdfNeedsAPassword_SaysSo()
    {
        // A standard security handler (RC4, 40 bit) whose user password is not the empty one.
        var zeros = new string('0', 64);
        var bytes = System.Text.Encoding.ASCII.GetBytes($"""
            %PDF-1.4
            1 0 obj << /Type /Catalog /Pages 2 0 R >> endobj
            2 0 obj << /Type /Pages /Kids [] /Count 0 >> endobj
            3 0 obj << /Filter /Standard /V 1 /R 2 /O <{zeros}> /U <{zeros}> /P -4 >> endobj
            trailer << /Size 4 /Root 1 0 R /Encrypt 3 0 R /ID [<00112233445566778899aabbccddeeff><00112233445566778899aabbccddeeff>] >>
            %%EOF
            """);
        using var stream = new MemoryStream(bytes);

        var exception = await Assert.ThrowsAsync<InvalidDataException>(() => CreateExtractor().ExtractAsync(
            stream, "locked.pdf", null, TestContext.Current.CancellationToken));

        Assert.Contains("password", exception.Message);
    }

    [Theory]
    [InlineData("empty.docx")]
    [InlineData("empty.xlsx")]
    public async Task ExtractAsync_WhenTheFileIsEmpty_ThrowsInvalidDataException(string fileName)
    {
        using var stream = new MemoryStream();

        await Assert.ThrowsAsync<InvalidDataException>(() => CreateExtractor().ExtractAsync(
            stream, fileName, null, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ExtractAsync_WhenAValidZipHasNoWorkbookParts_ThrowsInvalidDataException()
    {
        const string fileName = "notooxml.xlsx";
        using var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            using var writer = new StreamWriter(archive.CreateEntry("hello.txt").Open());
            writer.Write("hello");
        }

        stream.Position = 0;

        await Assert.ThrowsAsync<InvalidDataException>(() => CreateExtractor().ExtractAsync(
            stream, fileName, null, TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("bomb.docx")]
    [InlineData("bomb.xlsx")]
    public async Task ExtractAsync_WhenTheArchiveIsAZipBomb_ThrowsInvalidDataException(string fileName)
    {
        using var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            using var entry = archive.CreateEntry("bomb.xml", CompressionLevel.SmallestSize).Open();
            entry.Write(new byte[10_000_000]);
        }

        stream.Position = 0;

        var exception = await Assert.ThrowsAsync<InvalidDataException>(() => CreateExtractor().ExtractAsync(
            stream, fileName, null, TestContext.Current.CancellationToken));

        Assert.Contains("suspicious compression ratio", exception.Message);
    }

    [Fact]
    public async Task ExtractAsync_WhenAParserFails_KeepsTheOriginalExceptionAsInnerException()
    {
        var failure = new FormatException("parser detail that must not reach the client");
        var extractor = CreateExtractor(new ThrowingFactory(failure));
        using var stream = new MemoryStream([1, 2, 3]);

        var exception = await Assert.ThrowsAsync<InvalidDataException>(() => extractor.ExtractAsync(
            stream, "broken.docx", null, TestContext.Current.CancellationToken));

        Assert.Same(failure, exception.InnerException);
        Assert.DoesNotContain("parser detail", exception.Message);
    }

    [Theory]
    [MemberData(nameof(PassThroughExceptions))]
    public async Task ExtractAsync_DoesNotWrapCancellationOrUsageErrors(Exception failure)
    {
        var extractor = CreateExtractor(new ThrowingFactory(failure));
        using var stream = new MemoryStream([1, 2, 3]);

        var exception = await Assert.ThrowsAnyAsync<Exception>(() => extractor.ExtractAsync(
            stream, "broken.docx", null, TestContext.Current.CancellationToken));

        Assert.Same(failure, exception);
    }

    public static TheoryData<Exception> PassThroughExceptions() => new()
    {
        new OperationCanceledException(),
        new NotSupportedException("unsupported"),
        new ArgumentException("bad argument")
    };

    [Fact]
    public async Task ExtractAsync_DoesNotWrapParserFailuresForOtherExtensions()
    {
        var failure = new FormatException("not wrapped");
        var extractor = CreateExtractor(new ThrowingFactory(failure));
        using var stream = new MemoryStream([1, 2, 3]);

        var exception = await Assert.ThrowsAsync<FormatException>(() => extractor.ExtractAsync(
            stream, "notes.markdown", null, TestContext.Current.CancellationToken));

        Assert.Same(failure, exception);
    }

    private sealed class ThrowingFactory(Exception failure) : DocumentParserFactory
    {
        public override IDocumentParser CreateParser(string extension) => new ThrowingParser(failure);
    }

    private sealed class ThrowingParser(Exception failure) : IDocumentParser
    {
        public bool CanParse(string extension) => true;

        public Task<DocumentContent> ParseAsync(
            Stream stream, string fileName, CancellationToken cancellationToken = default)
            => throw failure;
    }
}
