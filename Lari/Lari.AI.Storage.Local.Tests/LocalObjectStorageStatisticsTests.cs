using Lari.AI.Storage.Domain;
using Lari.AI.Storage.Local.Configuration;
using Lari.AI.Storage.Local.Infrastructure;
using Microsoft.Extensions.Options;
using Xunit;

namespace Lari.AI.Storage.Local.Tests;

public sealed class LocalObjectStorageStatisticsTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"lari-storage-stats-{Guid.NewGuid():N}");
    private readonly LocalFileObjectStorage _storage;

    public LocalObjectStorageStatisticsTests()
    {
        Directory.CreateDirectory(_root);
        _storage = new LocalFileObjectStorage(Options.Create(new LocalStorageOptions { RootPath = _root }));
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best-effort cleanup */ }
    }

    private Task PutAsync(string key, int size)
        => _storage.PutAsync(new StoredObject(key, new byte[size], "application/octet-stream", size, FileName: "f.bin"), Ct);

    [Fact]
    public async Task CountsFilesAndBytesAndSkipsSidecars()
    {
        await PutAsync("a/one.bin", 10);
        await PutAsync("a/b/two.bin", 20);
        await PutAsync("three.bin", 5);
        // A leftover temporary file of an interrupted write is the provider's, not an object.
        await File.WriteAllBytesAsync(Path.Combine(_root, "a", "one.bin.0123.tmp"), new byte[999], Ct);

        var counted = await _storage.GetStatisticsAsync(null, 1000, Ct);

        Assert.Equal(3, counted.Files);
        Assert.Equal(35, counted.Bytes);
        Assert.False(counted.Truncated);
    }

    [Fact]
    public async Task ARepeatedPrefixCountsOnlyThatPrefix()
    {
        await PutAsync("a/one.bin", 10);
        await PutAsync("b/two.bin", 20);

        var counted = await _storage.GetStatisticsAsync("a/", 1000, Ct);

        Assert.Equal(1, counted.Files);
        Assert.Equal(10, counted.Bytes);
    }

    [Fact]
    public async Task TruncatesAtTheCap()
    {
        for (var i = 0; i < 6; i++)
        {
            await PutAsync($"k/{i}.bin", 2);
        }

        var counted = await _storage.GetStatisticsAsync(null, 4, Ct);

        Assert.True(counted.Truncated);
        Assert.Equal(4, counted.Files);
        Assert.Equal(8, counted.Bytes);
    }

    [Fact]
    public async Task AnEmptyRootHasNoFiles()
    {
        var counted = await _storage.GetStatisticsAsync(null, 10, Ct);

        Assert.Equal(new Lari.AI.Storage.Ports.ObjectStorageStatistics(0, 0, false), counted);
    }
}
