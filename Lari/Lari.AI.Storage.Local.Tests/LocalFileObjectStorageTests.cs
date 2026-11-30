using Lari.AI.Storage.Domain;
using Lari.AI.Storage.Local.Configuration;
using Lari.AI.Storage.Local.Infrastructure;
using Lari.AI.Storage.Ports;
using Microsoft.Extensions.Options;
using Xunit;

namespace Lari.AI.Storage.Local.Tests;

public sealed class LocalFileObjectStorageTests : IAsyncLifetime
{
    private string? _rootPath;
    private LocalFileObjectStorage? _storage;

    public ValueTask InitializeAsync()
    {
        _rootPath = Path.Combine(Path.GetTempPath(), $"lari-storage-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_rootPath);

        var options = Options.Create(new LocalStorageOptions { RootPath = _rootPath });
        _storage = new LocalFileObjectStorage(options);
        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        if (_rootPath is not null && Directory.Exists(_rootPath))
        {
            try
            {
                Directory.Delete(_rootPath, recursive: true);
            }
            catch
            {
            }
        }

        return ValueTask.CompletedTask;
    }

    [Fact]
    public async Task PutAsync_ThenGetAsync_RoundTripsSidecarMetadata()
    {
        var obj = new StoredObject("folder/test.txt", [1, 2, 3], "text/plain", SizeBytes: 3, FileName: "test.txt");

        await _storage!.PutAsync(obj, TestContext.Current.CancellationToken);
        var loaded = await _storage!.GetAsync("folder/test.txt", TestContext.Current.CancellationToken);

        Assert.NotNull(loaded);
        Assert.Equal("test.txt", loaded.FileName);
        Assert.Equal("text/plain", loaded.ContentType);
        Assert.Equal([1, 2, 3], loaded.Content);
    }

    [Fact]
    public async Task PutAsync_LeavesNoTempFilesBehind()
    {
        // PutAsync must not leave the shared fixed-path temp file behind
        // (and, since the fix, must not leave any unique temp file either).
        var obj = new StoredObject("atomic.bin", [7, 8, 9], "application/octet-stream", SizeBytes: 3);

        await _storage!.PutAsync(obj, TestContext.Current.CancellationToken);

        Assert.True(File.Exists(Path.Combine(_rootPath!, "atomic.bin")));
        Assert.Empty(Directory.EnumerateFiles(_rootPath!, "*.tmp", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task PutAsync_ConcurrentWritesToSameKey_SucceedAndEndConsistent()
    {
        // the previous fixed "<key>.tmp" temp path made concurrent writers
        // of the same key race (IOException / torn content on Windows). Each
        // write must use its own temp file and the final state must equal one
        // of the written contents.
        var contents = Enumerable.Range(0, 8)
            .Select(i => new StoredObject(
                "concurrent.bin",
                Enumerable.Repeat((byte)(i + 1), 4096).ToArray(),
                "application/octet-stream",
                SizeBytes: 4096,
                FileName: "concurrent.bin"))
            .ToArray();

        await Task.WhenAll(contents.Select(c => _storage!.PutAsync(c, TestContext.Current.CancellationToken)));

        var loaded = await _storage!.GetAsync("concurrent.bin", TestContext.Current.CancellationToken);
        Assert.NotNull(loaded);
        Assert.Contains(contents, c => c.Content.SequenceEqual(loaded!.Content));
        Assert.Equal("application/octet-stream", loaded.ContentType);
        Assert.Equal("concurrent.bin", loaded.FileName);
        Assert.Empty(Directory.EnumerateFiles(_rootPath!, "*.tmp", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task GetAsync_CorruptSidecar_FallsBackToDefaultsInsteadOfThrowing()
    {
        // a corrupt/partial sidecar (e.g. written before sidecar writes
        // became atomic) must not surface an unhandled JsonException.
        var obj = new StoredObject("corrupt.bin", [1, 2, 3], "text/plain", SizeBytes: 3, FileName: "corrupt.bin");
        await _storage!.PutAsync(obj, TestContext.Current.CancellationToken);

        await File.WriteAllTextAsync(Path.Combine(_rootPath!, "corrupt.bin.lari.json"), "{ not valid json !", TestContext.Current.CancellationToken);

        var loaded = await _storage!.GetAsync("corrupt.bin", TestContext.Current.CancellationToken);

        Assert.NotNull(loaded);
        Assert.Equal([1, 2, 3], loaded.Content);
        Assert.Equal("application/octet-stream", loaded.ContentType);
        Assert.Null(loaded.FileName);
    }

    [Fact]
    public async Task PutAsync_SidecarSuffixedKey_Throws()
    {
        // a key ending in the sidecar suffix would collide with another
        // object's metadata file ("a" vs "a.lari.json").
        var obj = new StoredObject("a.lari.json", [1], "text/plain", SizeBytes: 1);

        await Assert.ThrowsAsync<ArgumentException>(() => _storage!.PutAsync(obj, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task PutAsync_KeyWithSegmentEndingInSidecarSuffix_Throws()
    {
        var obj = new StoredObject("folder/a.lari.json", [1], "text/plain", SizeBytes: 1);

        await Assert.ThrowsAsync<ArgumentException>(() => _storage!.PutAsync(obj, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task PutAsync_KeyEndingInTempSuffix_Throws()
    {
        // keys ending in the reserved temp suffix would be indistinguishable
        // from an in-flight write and hidden by ListAsync.
        var obj = new StoredObject("a.tmp", [1], "text/plain", SizeBytes: 1);

        await Assert.ThrowsAsync<ArgumentException>(() => _storage!.PutAsync(obj, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ListAsync_ExcludesLeftoverTempFiles()
    {
        // a leftover temp file (from a crash mid-write) must not appear as
        // a phantom key in listings.
        await _storage!.PutAsync(new StoredObject("visible.bin", [1], "text/plain", SizeBytes: 1), TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(_rootPath!, "phantom.bin.abc123.tmp"), "partial", TestContext.Current.CancellationToken);

        var listed = await _storage.ListAsync(null, TestContext.Current.CancellationToken);

        Assert.Equal(["visible.bin"], listed);
    }

    [Theory]
    [InlineData("bad:name.bin")]
    [InlineData("question?.bin")]
    [InlineData("star*.bin")]
    public async Task PutAsync_WindowsInvalidCharacterKey_Throws(string key)
    {
        // characters Windows cannot use in a file name are rejected on
        // every OS so a local storage tree remains portable between hosts.
        var obj = new StoredObject(key, [1], "text/plain", SizeBytes: 1);

        await Assert.ThrowsAsync<ArgumentException>(() => _storage!.PutAsync(obj, TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("CON")]
    [InlineData("NUL")]
    [InlineData("con.txt")]
    [InlineData("folder/COM1/data.bin")]
    [InlineData("aux.png")]
    public async Task PutAsync_ReservedDeviceNameKey_Throws(string key)
    {
        // Windows-reserved device names are unsanitized today; the storage
        // root must not attempt to create them.
        var obj = new StoredObject(key, [1], "text/plain", SizeBytes: 1);

        await Assert.ThrowsAsync<ArgumentException>(() => _storage!.PutAsync(obj, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task PutAsync_KeyWithTrailingDotInSegment_Throws()
    {
        // Windows strips trailing dots/spaces, so "name." would silently
        // collide with "name".
        var obj = new StoredObject("name./bin", [1], "text/plain", SizeBytes: 1);

        await Assert.ThrowsAsync<ArgumentException>(() => _storage!.PutAsync(obj, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task PutAsync_KeyWithEmbeddedDoubleDot_IsAllowed()
    {
        // the previous over-broad key.Contains("..") check rejected benign
        // keys like "na..me.bin"; only a literal ".." path segment is traversal.
        var obj = new StoredObject("folder/na..me.bin", [1, 2, 3], "text/plain", SizeBytes: 3);

        await _storage!.PutAsync(obj, TestContext.Current.CancellationToken);

        var loaded = await _storage!.GetAsync("folder/na..me.bin", TestContext.Current.CancellationToken);
        Assert.NotNull(loaded);
        Assert.Equal([1, 2, 3], loaded.Content);
    }

    [Fact]
    public async Task PutAsync_AbsolutePathKey_Throws()
    {
        var obj = new StoredObject("/absolute/path.bin", [1], "text/plain", SizeBytes: 1);

        await Assert.ThrowsAsync<ArgumentException>(() => _storage!.PutAsync(obj, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task PutAsync_TraversalKey_Throws()
    {
        var obj = new StoredObject("../escape.bin", [1], "text/plain", SizeBytes: 1);

        await Assert.ThrowsAsync<ArgumentException>(() => _storage!.PutAsync(obj, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task PutAsync_EmptyKey_Throws()
    {
        var obj = new StoredObject("", [1], "text/plain", SizeBytes: 1);

        await Assert.ThrowsAsync<ArgumentException>(() => _storage!.PutAsync(obj, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task PutAsync_WhitespaceKey_Throws()
    {
        var obj = new StoredObject("   ", [1], "text/plain", SizeBytes: 1);

        await Assert.ThrowsAsync<ArgumentException>(() => _storage!.PutAsync(obj, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task PutAsync_DotSegmentKey_Throws()
    {
        var obj = new StoredObject("folder/./file.bin", [1], "text/plain", SizeBytes: 1);

        await Assert.ThrowsAsync<ArgumentException>(() => _storage!.PutAsync(obj, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task DeleteAsync_RemovesSidecar()
    {
        var obj = new StoredObject("with-sidecar.bin", [1], "text/plain", SizeBytes: 1);
        await _storage!.PutAsync(obj, TestContext.Current.CancellationToken);

        var deleted = await _storage.DeleteAsync("with-sidecar.bin", TestContext.Current.CancellationToken);

        Assert.True(deleted);
        var sidecarPath = Path.Combine(_rootPath!, "with-sidecar.bin.lari.json");
        Assert.False(File.Exists(sidecarPath));
    }

    [Fact]
    public async Task GetAsync_MissingKey_ReturnsNull()
    {
        var loaded = await _storage!.GetAsync("missing.bin", TestContext.Current.CancellationToken);

        Assert.Null(loaded);
    }

    [Fact]
    public async Task ListAsync_ByPrefix_ReturnsMatchingKeys()
    {
        await _storage!.PutAsync(new StoredObject("prefix/a.bin", [1], "text/plain", SizeBytes: 1), TestContext.Current.CancellationToken);
        await _storage.PutAsync(new StoredObject("prefix/b.bin", [2], "text/plain", SizeBytes: 1), TestContext.Current.CancellationToken);
        await _storage.PutAsync(new StoredObject("other/c.bin", [3], "text/plain", SizeBytes: 1), TestContext.Current.CancellationToken);

        var listed = await _storage.ListAsync("prefix/", TestContext.Current.CancellationToken);

        Assert.Equal(2, listed.Count);
        Assert.Contains("prefix/a.bin", listed);
        Assert.Contains("prefix/b.bin", listed);
    }

    [Fact]
    public async Task ListAsync_NoPrefix_ReturnsAllKeys()
    {
        await _storage!.PutAsync(new StoredObject("a.bin", [1], "text/plain", SizeBytes: 1), TestContext.Current.CancellationToken);
        await _storage.PutAsync(new StoredObject("b.bin", [2], "text/plain", SizeBytes: 1), TestContext.Current.CancellationToken);

        var listed = await _storage.ListAsync(null, TestContext.Current.CancellationToken);

        Assert.Equal(2, listed.Count);
    }

    [Fact]
    public async Task PutAsync_Stream_ThenOpenRead_RoundTripsLargeContent()
    {
        // streamed put/get must handle payloads well beyond the byte[]
        // comfort zone without materializing through GetAsync's ReadAllBytes.
        var content = new byte[4 * 1024 * 1024];
        new Random(7).NextBytes(content);

        await _storage!.PutAsync(
            new MemoryStream(content),
            "big.bin",
            "application/octet-stream",
            sizeBytes: content.LongLength,
            cancellationToken: TestContext.Current.CancellationToken);

        var stream = await _storage!.OpenReadAsync("big.bin", TestContext.Current.CancellationToken);

        Assert.NotNull(stream);
        await using (stream)
        {
            using var buffer = new MemoryStream();
            await stream.CopyToAsync(buffer, TestContext.Current.CancellationToken);
            Assert.Equal(content, buffer.ToArray());
        }
    }

    [Fact]
    public async Task PutAsync_Stream_ThenGetAsync_RoundTripsSidecarMetadata()
    {
        // streamed writes must persist the same sidecar metadata as the
        // byte[] path (FileName/ContentType), so GetAsync reads it back.
        await _storage!.PutAsync(
            new MemoryStream([1, 2, 3]),
            "streamed.txt",
            "text/plain",
            sizeBytes: 3,
            fileName: "streamed.txt",
            cancellationToken: TestContext.Current.CancellationToken);

        var loaded = await _storage!.GetAsync("streamed.txt", TestContext.Current.CancellationToken);

        Assert.NotNull(loaded);
        Assert.Equal("streamed.txt", loaded.FileName);
        Assert.Equal("text/plain", loaded.ContentType);
        Assert.Equal([1, 2, 3], loaded.Content);
    }

    [Fact]
    public async Task PutAsync_Stream_LeavesNoTempFilesBehind()
    {
        // the atomic streamed write must clean up its temp file, exactly
        // like the byte[] path.
        await _storage!.PutAsync(
            new MemoryStream([1, 2, 3]),
            "stream.bin",
            "text/plain",
            sizeBytes: 3,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(File.Exists(Path.Combine(_rootPath!, "stream.bin")));
        Assert.Empty(Directory.EnumerateFiles(_rootPath!, "*.tmp", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task PutAsync_Stream_CancelledBeforeWrite_LeavesNoObjectOrTempFile()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _storage!.PutAsync(
            new MemoryStream([1, 2, 3]),
            "cancelled.bin",
            "text/plain",
            sizeBytes: 3,
            cancellationToken: cts.Token));

        Assert.Null(await _storage!.GetAsync("cancelled.bin", TestContext.Current.CancellationToken));
        Assert.Empty(Directory.EnumerateFiles(_rootPath!, "*.tmp", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task OpenReadAsync_InvalidKey_Throws()
    {
        // The read path must apply the same key validation as writes.
        await Assert.ThrowsAsync<ArgumentException>(() => _storage!.OpenReadAsync("../escape.bin", TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task TryGetPublicUrlAsync_ReturnsNull_NoPublicServingEndpointByDesign()
    {
        // storage-local does not override the interface default,
        // since a single-process disk store has no public serving endpoint.
        IObjectStorage storage = _storage!;
        await storage.PutAsync(new StoredObject("video.mp4", [1, 2, 3], "video/mp4", 3), TestContext.Current.CancellationToken);

        var url = await storage.TryGetPublicUrlAsync("video.mp4", TimeSpan.FromMinutes(15), TestContext.Current.CancellationToken);

        Assert.Null(url);
    }
}
