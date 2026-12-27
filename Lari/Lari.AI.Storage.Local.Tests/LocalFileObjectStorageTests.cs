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
    public async Task OpenReadAsync_WithARange_ReturnsOnlyThoseBytes()
    {
        await _storage!.PutAsync(new StoredObject("folder/r.bin", [1, 2, 3, 4, 5, 6], "application/octet-stream", 6, "r.bin"), TestContext.Current.CancellationToken);

        await using var middle = await _storage.OpenReadAsync("folder/r.bin", 2, 3, TestContext.Current.CancellationToken);
        await using var tail = await _storage.OpenReadAsync("folder/r.bin", 4, null, TestContext.Current.CancellationToken);

        Assert.Equal([3, 4, 5], await ReadAllAsync(middle!));
        Assert.Equal([5, 6], await ReadAllAsync(tail!));
        Assert.Null(await _storage.OpenReadAsync("folder/missing.bin", 2, 3, TestContext.Current.CancellationToken));
    }

    private static async Task<byte[]> ReadAllAsync(Stream stream)
    {
        using var copy = new MemoryStream();
        await stream.CopyToAsync(copy, TestContext.Current.CancellationToken);
        return copy.ToArray();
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

    private DirectoryInfo? TryCreateLinkedFolder(string linkName, out DirectoryInfo outside)
    {
        outside = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"lari-storage-outside-{Guid.NewGuid():N}"));
        File.WriteAllText(Path.Combine(outside.FullName, "secret.txt"), "outside");
        try
        {
            return Directory.CreateSymbolicLink(Path.Combine(_rootPath!, linkName), outside.FullName) is DirectoryInfo link ? link : null;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
        {
            if (OperatingSystem.IsWindows())
            {
                // A junction needs no privilege.
                var linkPath = Path.Combine(_rootPath!, linkName);
                using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{linkPath}\" \"{outside.FullName}\"")
                {
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                });
                process!.StandardOutput.ReadToEnd();
                process.WaitForExit();
                if (Directory.Exists(linkPath))
                {
                    return new DirectoryInfo(linkPath);
                }
            }

            outside.Delete(recursive: true);
            return null;
        }
    }

    [Fact]
    public async Task AKeyThroughAFolderLink_IsRefusedForReadsWritesAndListings()
    {
        var link = TryCreateLinkedFolder("tenant", out var outside);
        if (link is null)
        {
            Assert.Skip("This account cannot create symbolic links.");
        }

        try
        {
            var ct = TestContext.Current.CancellationToken;
            await Assert.ThrowsAsync<ArgumentException>(() => _storage!.GetAsync("tenant/secret.txt", ct));
            await Assert.ThrowsAsync<ArgumentException>(() => _storage!.OpenReadAsync("tenant/secret.txt", ct));
            await Assert.ThrowsAsync<ArgumentException>(() => _storage!.PutAsync(new StoredObject("tenant/new.txt", [1], "text/plain", 1), ct));
            await Assert.ThrowsAsync<ArgumentException>(() => _storage!.DeleteAsync("tenant/secret.txt", ct));
            Assert.False(File.Exists(Path.Combine(outside.FullName, "new.txt")));
            Assert.DoesNotContain("tenant/secret.txt", await _storage!.ListAsync(null, ct));
            Assert.Empty(await _storage!.ListAsync("tenant/", ct));
            var stats = await _storage.GetStatisticsAsync(null, 100, ct);
            Assert.Equal(0, stats.Files);
        }
        finally
        {
            link.Delete();
            outside.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task AFileLink_IsRefused()
    {
        var outside = Path.Combine(Path.GetTempPath(), $"lari-storage-outside-{Guid.NewGuid():N}.txt");
        await File.WriteAllTextAsync(outside, "outside", TestContext.Current.CancellationToken);
        try
        {
            try
            {
                File.CreateSymbolicLink(Path.Combine(_rootPath!, "alias.txt"), outside);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
            {
                Assert.Skip("This account cannot create symbolic links.");
            }

            await Assert.ThrowsAsync<ArgumentException>(() => _storage!.GetAsync("alias.txt", TestContext.Current.CancellationToken));
            Assert.DoesNotContain("alias.txt", await _storage!.ListAsync(null, TestContext.Current.CancellationToken));
        }
        finally
        {
            File.Delete(Path.Combine(_rootPath!, "alias.txt"));
            File.Delete(outside);
        }
    }

    [Fact]
    public async Task ListAsync_WithAPartialSegmentPrefix_StillMatchesByTextPrefix()
    {
        var ct = TestContext.Current.CancellationToken;
        foreach (var key in new[] { "t1/doc.txt", "t1/docs/a.txt", "t1/other/b.txt", "t2/docs/c.txt" })
        {
            await _storage!.PutAsync(new StoredObject(key, [1], "text/plain", 1), ct);
        }

        Assert.Equal(["t1/doc.txt", "t1/docs/a.txt"], await _storage!.ListAsync("t1/doc", ct));
        Assert.Equal(["t1/docs/a.txt"], await _storage.ListAsync("t1/docs/", ct));
        Assert.Equal(["t1/doc.txt", "t1/docs/a.txt", "t1/other/b.txt"], await _storage.ListAsync("t1", ct));
        Assert.Empty(await _storage.ListAsync("../", ct));
        Assert.Empty(await _storage.ListAsync("nothing/here", ct));
    }

    [Fact]
    public async Task PutAsync_WhenTheSidecarCannotBeReplaced_LeavesThePreviousObjectUntouched()
    {
        var ct = TestContext.Current.CancellationToken;
        await _storage!.PutAsync(new StoredObject("keep.bin", [1, 1, 1], "text/plain", 3, "keep.bin"), ct);
        var sidecar = Path.Combine(_rootPath!, "keep.bin.lari.json");
        File.Delete(sidecar);
        Directory.CreateDirectory(sidecar);

        await Assert.ThrowsAnyAsync<Exception>(() => _storage.PutAsync(new StoredObject("keep.bin", [9, 9, 9, 9], "text/plain", 4, "keep.bin"), ct));

        Assert.Equal([1, 1, 1], await File.ReadAllBytesAsync(Path.Combine(_rootPath!, "keep.bin"), ct));
        Assert.Empty(Directory.GetFiles(_rootPath!, "*.tmp"));
    }

    [Fact]
    public async Task GetAsync_OfAnObjectLargerThanTheReadLimit_RefusesWhileTheStreamStillWorks()
    {
        var root = Path.Combine(Path.GetTempPath(), $"lari-storage-limit-{Guid.NewGuid():N}");
        try
        {
            var storage = new LocalFileObjectStorage(Options.Create(new LocalStorageOptions { RootPath = root, MaxBufferedReadBytes = 4 }));
            var ct = TestContext.Current.CancellationToken;
            await storage.PutAsync(new StoredObject("big.bin", [1, 2, 3, 4, 5], "application/octet-stream", 5), ct);
            await storage.PutAsync(new StoredObject("ok.bin", [1, 2, 3, 4], "application/octet-stream", 4), ct);

            await Assert.ThrowsAsync<InvalidOperationException>(() => storage.GetAsync("big.bin", ct));
            Assert.Equal(4, (await storage.GetAsync("ok.bin", ct))!.Content.Length);
            await using var stream = await storage.OpenReadAsync("big.bin", ct);
            Assert.NotNull(stream);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task OpenReadAsync_WhenTheFileDisappearsBetweenTheCheckAndTheOpen_ReturnsNull()
    {
        // The existence check and the open are one step now: a missing file is a null, never an exception.
        Assert.Null(await _storage!.OpenReadAsync("gone/never.bin", TestContext.Current.CancellationToken));
        Assert.Null(await _storage.GetInfoAsync("gone/never.bin", TestContext.Current.CancellationToken));
    }
}
