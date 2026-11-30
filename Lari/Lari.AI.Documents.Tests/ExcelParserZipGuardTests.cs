using System.IO.Compression;
using Xunit;

namespace Lari.AI.Documents.Tests;

public class ExcelParserZipGuardTests
{
    [Theory]
    [InlineData("report.xlsx")]
    [InlineData("payload.dat")]
    [InlineData("report.xls")]
    public async Task ParseStructuredAsync_GuardsZipContentRegardlessOfFileName(string fileName)
    {
        // A zip bomb renamed to a non-.xlsx name must still be refused by the
        // content-based guard before ExcelDataReader touches it.
        using var stream = CreateHighlyCompressibleArchive();
        var parser = new ExcelParser();

        var exception = await Assert.ThrowsAsync<InvalidDataException>(
            () => parser.ParseStructuredAsync(stream, fileName, TestContext.Current.CancellationToken));

        Assert.Contains("suspicious compression ratio", exception.Message);
    }

    private static MemoryStream CreateHighlyCompressibleArchive()
    {
        var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            var entry = archive.CreateEntry("bomb.xml", CompressionLevel.SmallestSize);
            using var entryStream = entry.Open();
            entryStream.Write(new byte[10_000_000]);
        }

        stream.Position = 0;
        return stream;
    }
}
