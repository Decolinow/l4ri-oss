using Lari.AI.Documents.Security;
using System.IO.Compression;
using Xunit;

namespace Lari.AI.Documents.Tests;

public class ZipBombGuardTests
{
    private const int OneMegabyte = 1024 * 1024;

    [Fact]
    public void Validate_AllowsAnOrdinaryArchiveAndRewindsTheStream()
    {
        using var stream = CreateArchive(("normal.txt", "Hello, world!"));

        ZipBombGuard.Validate(stream);

        Assert.Equal(0, stream.Position);
    }

    [Fact]
    public void Validate_StopsWhenTheCallerCancels()
    {
        using var stream = CreateArchive(RandomBytes(2 * OneMegabyte, seed: 7));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        Assert.Throws<OperationCanceledException>(() => ZipBombGuard.Validate(stream, ZipBombLimits.Default, cancelled.Token));
        Assert.Equal(0, stream.Position);
    }

    [Fact]
    public void ValidateIfZipArchive_StopsWhenTheCallerCancels_AndIgnoresOtherContent()
    {
        using var zip = CreateArchive(RandomBytes(OneMegabyte, seed: 8));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        using var text = new MemoryStream("plain text"u8.ToArray());

        Assert.Throws<OperationCanceledException>(() => ZipBombGuard.ValidateIfZipArchive(zip, cancelled.Token));
        ZipBombGuard.ValidateIfZipArchive(text, cancelled.Token);
    }

    [Fact]
    public void Validate_RejectsAHighCompressionRatioEntry()
    {
        // Highly repetitive content is the classic zip-bomb technique: a
        // small compressed file that declares (and, if decompressed, would
        // produce) a disproportionately large amount of data.
        using var stream = CreateArchive(("bomb.txt", new string('A', 10_000_000)));

        var exception = Assert.Throws<InvalidDataException>(
            () => ZipBombGuard.Validate(stream));

        Assert.Contains("suspicious compression ratio", exception.Message);
    }

    [Fact]
    public void Validate_RejectsTooManyEntries()
    {
        using var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            for (var i = 0; i < 5_001; i++)
            {
                archive.CreateEntry($"entry-{i}.txt");
            }
        }

        stream.Position = 0;

        var exception = Assert.Throws<InvalidDataException>(
            () => ZipBombGuard.Validate(stream));

        Assert.Contains("compressed entries", exception.Message);
    }

    [Fact]
    public void Validate_RejectsAnEntryLargerThanTheSingleEntryLimit()
    {
        // Random bytes keep the compression ratio near 1, so only the size
        // limit can refuse this archive.
        using var stream = CreateArchive(RandomBytes(2 * OneMegabyte, seed: 1));
        var limits = new ZipBombLimits(MaxSingleEntryUncompressedBytes: OneMegabyte);

        var exception = Assert.Throws<InvalidDataException>(
            () => ZipBombGuard.Validate(stream, limits, TestContext.Current.CancellationToken));

        Assert.Contains("maximum allowed uncompressed size", exception.Message);
    }

    [Fact]
    public void Validate_RejectsAnArchiveWhoseTotalSizeExceedsTheArchiveLimit()
    {
        // Each entry is within the per-entry limit; only the archive-wide cap
        // of 1 MB refuses the pair.
        using var stream = CreateArchive(
            RandomBytes(600 * 1024, seed: 2),
            RandomBytes(600 * 1024, seed: 3));
        var limits = new ZipBombLimits(
            MaxSingleEntryUncompressedBytes: 2 * OneMegabyte,
            MaxTotalUncompressedBytes: OneMegabyte);

        var exception = Assert.Throws<InvalidDataException>(
            () => ZipBombGuard.Validate(stream, limits, TestContext.Current.CancellationToken));

        Assert.Contains("total uncompressed size", exception.Message);
    }

    [Fact]
    public void Validate_AcceptsAnArchiveWithinTheLimits()
    {
        using var stream = CreateArchive(("a.txt", "alpha"), ("b.txt", "beta"));
        var limits = new ZipBombLimits(MaxSingleEntryUncompressedBytes: OneMegabyte);

        ZipBombGuard.Validate(stream, limits, TestContext.Current.CancellationToken);

        Assert.Equal(0, stream.Position);
    }

    [Fact]
    public void IsZipArchive_DetectsZipContentRegardlessOfAnyFileName()
    {
        using var zip = CreateArchive(("a.txt", "alpha"));
        using var notZip = new MemoryStream("plain text"u8.ToArray());

        Assert.True(ZipBombGuard.IsZipArchive(zip));
        Assert.Equal(0, zip.Position);
        Assert.False(ZipBombGuard.IsZipArchive(notZip));
        Assert.Equal(0, notZip.Position);
    }

    private static byte[] RandomBytes(int length, int seed)
    {
        var bytes = new byte[length];
        new Random(seed).NextBytes(bytes);
        return bytes;
    }

    private static MemoryStream CreateArchive(params (string Name, string Content)[] entries)
    {
        var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, content) in entries)
            {
                var entry = archive.CreateEntry(name, CompressionLevel.SmallestSize);
                using var entryStream = entry.Open();
                using var writer = new StreamWriter(entryStream);
                writer.Write(content);
            }
        }

        stream.Position = 0;
        return stream;
    }

    private static MemoryStream CreateArchive(params byte[][] contents)
    {
        var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            for (var i = 0; i < contents.Length; i++)
            {
                var entry = archive.CreateEntry($"data-{i}.bin", CompressionLevel.Optimal);
                using var entryStream = entry.Open();
                entryStream.Write(contents[i]);
            }
        }

        stream.Position = 0;
        return stream;
    }
}
