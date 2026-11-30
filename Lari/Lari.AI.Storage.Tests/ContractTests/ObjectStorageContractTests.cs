using Lari.AI.Storage.Domain;
using Lari.AI.Storage.Ports;
using Xunit;

namespace Lari.AI.Storage.Tests.ContractTests;

/// <summary>
/// Behavioral contract every <see cref="IObjectStorage"/> provider must
/// satisfy: put/get round-trip, missing-key null,
/// overwrite, delete, exists, list-by-prefix, and the stream-based put/open
/// path. Provider test projects subclass this suite with a factory over
/// their own storage root, so every provider is held to the identical contract
/// without duplicating assertions.
/// </summary>
public abstract class ObjectStorageContractTests : IAsyncLifetime
{
    private IObjectStorage? _storage;

    protected abstract Task<IObjectStorage?> CreateStorageAsync();

    /// <summary>Reason shown when <see cref="CreateStorageAsync"/> returned <c>null</c> and the tests are skipped.</summary>
    protected virtual string UnavailableReason => "This provider's backing storage is not reachable.";

    protected virtual ValueTask DisposeStorageAsync() => ValueTask.CompletedTask;

    public async ValueTask InitializeAsync() => _storage = await CreateStorageAsync();

    public ValueTask DisposeAsync() => DisposeStorageAsync();

    [Fact]
    public async Task PutAsync_ThenGetAsync_RoundTripsContentTypeSizeAndFileName()
    {
        var storage = RequireStorage();
        var obj = new StoredObject(
            NewKey(),
            [1, 2, 3, 4],
            "image/png",
            SizeBytes: 4,
            FileName: "photo.png");

        var storedKey = await storage.PutAsync(obj, TestContext.Current.CancellationToken);
        var loaded = await storage.GetAsync(storedKey, TestContext.Current.CancellationToken);

        Assert.NotNull(loaded);
        Assert.Equal(storedKey, loaded.Key);
        Assert.Equal(obj.Content, loaded.Content);
        Assert.Equal(obj.ContentType, loaded.ContentType);
        Assert.Equal(obj.SizeBytes, loaded.SizeBytes);
        Assert.Equal(obj.FileName, loaded.FileName);
    }

    [Fact]
    public async Task GetAsync_WhenKeyMissing_ReturnsNull()
    {
        var storage = RequireStorage();

        var loaded = await storage.GetAsync(NewKey(), TestContext.Current.CancellationToken);

        Assert.Null(loaded);
    }

    [Fact]
    public async Task PutAsync_OverwritesExistingKey()
    {
        var storage = RequireStorage();
        var key = NewKey();
        await storage.PutAsync(
            new StoredObject(key, [1, 2], "text/plain", SizeBytes: 2),
            TestContext.Current.CancellationToken);

        await storage.PutAsync(
            new StoredObject(key, [9, 9, 9], "application/octet-stream", SizeBytes: 3, FileName: "new.bin"),
            TestContext.Current.CancellationToken);

        var loaded = await storage.GetAsync(key, TestContext.Current.CancellationToken);
        Assert.NotNull(loaded);
        Assert.Equal([9, 9, 9], loaded.Content);
        Assert.Equal("application/octet-stream", loaded.ContentType);
        Assert.Equal(3, loaded.SizeBytes);
        Assert.Equal("new.bin", loaded.FileName);
    }

    [Fact]
    public async Task DeleteAsync_RemovesObjectAndReturnsTrue()
    {
        var storage = RequireStorage();
        var key = NewKey();
        await storage.PutAsync(
            new StoredObject(key, [7], "text/plain", SizeBytes: 1),
            TestContext.Current.CancellationToken);

        var deleted = await storage.DeleteAsync(key, TestContext.Current.CancellationToken);

        Assert.True(deleted);
        Assert.False(await storage.ExistsAsync(key, TestContext.Current.CancellationToken));
        Assert.Null(await storage.GetAsync(key, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task DeleteAsync_WhenKeyMissing_ReturnsFalse()
    {
        var storage = RequireStorage();

        var deleted = await storage.DeleteAsync(NewKey(), TestContext.Current.CancellationToken);

        Assert.False(deleted);
    }

    [Fact]
    public async Task ExistsAsync_ReflectsStoredObjects()
    {
        var storage = RequireStorage();
        var key = NewKey();

        Assert.False(await storage.ExistsAsync(key, TestContext.Current.CancellationToken));

        await storage.PutAsync(
            new StoredObject(key, [1], "text/plain", SizeBytes: 1),
            TestContext.Current.CancellationToken);

        Assert.True(await storage.ExistsAsync(key, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ListAsync_WithoutPrefix_ReturnsAllKeys()
    {
        var storage = RequireStorage();
        var keyA = NewKey("a");
        var keyB = NewKey("b");
        await storage.PutAsync(new StoredObject(keyA, [1], "text/plain", SizeBytes: 1), TestContext.Current.CancellationToken);
        await storage.PutAsync(new StoredObject(keyB, [2], "text/plain", SizeBytes: 1), TestContext.Current.CancellationToken);

        var listed = await storage.ListAsync(null, TestContext.Current.CancellationToken);

        Assert.Contains(keyA, listed);
        Assert.Contains(keyB, listed);
    }

    [Fact]
    public async Task ListAsync_WithPrefix_ReturnsOnlyMatchingKeys()
    {
        var storage = RequireStorage();
        var prefix = $"contract-{Guid.NewGuid():N}/";
        await storage.PutAsync(new StoredObject($"{prefix}one", [1], "text/plain", SizeBytes: 1), TestContext.Current.CancellationToken);
        await storage.PutAsync(new StoredObject($"{prefix}two", [2], "text/plain", SizeBytes: 1), TestContext.Current.CancellationToken);
        await storage.PutAsync(new StoredObject($"other-{Guid.NewGuid():N}/three", [3], "text/plain", SizeBytes: 1), TestContext.Current.CancellationToken);

        var listed = await storage.ListAsync(prefix, TestContext.Current.CancellationToken);

        Assert.Equal(2, listed.Count);
        Assert.Contains($"{prefix}one", listed);
        Assert.Contains($"{prefix}two", listed);
    }

    [Fact]
    public async Task PutAsync_Stream_ThenGetAsync_RoundTripsContentAndMetadata()
    {
        var storage = RequireStorage();
        var key = NewKey();
        var content = new byte[64 * 1024];
        new Random(1234).NextBytes(content);

        var storedKey = await storage.PutAsync(
            new MemoryStream(content),
            key,
            "application/pdf",
            sizeBytes: content.LongLength,
            fileName: "report.pdf",
            TestContext.Current.CancellationToken);

        var loaded = await storage.GetAsync(storedKey, TestContext.Current.CancellationToken);

        Assert.NotNull(loaded);
        Assert.Equal(content, loaded.Content);
        Assert.Equal("application/pdf", loaded.ContentType);
        Assert.Equal("report.pdf", loaded.FileName);
        Assert.Equal(content.LongLength, loaded.SizeBytes);
    }

    [Fact]
    public async Task PutAsync_Stream_ThenOpenRead_RoundTripsContent()
    {
        var storage = RequireStorage();
        var key = NewKey();
        var content = new byte[32 * 1024];
        new Random(42).NextBytes(content);

        await storage.PutAsync(
            new MemoryStream(content),
            key,
            "application/octet-stream",
            sizeBytes: content.LongLength,
            cancellationToken: TestContext.Current.CancellationToken);

        var stream = await storage.OpenReadAsync(key, TestContext.Current.CancellationToken);

        Assert.NotNull(stream);
        await using (stream)
        {
            using var buffer = new MemoryStream();
            await stream.CopyToAsync(buffer, TestContext.Current.CancellationToken);
            Assert.Equal(content, buffer.ToArray());
        }
    }

    [Fact]
    public async Task OpenReadAsync_WhenKeyMissing_ReturnsNull()
    {
        var storage = RequireStorage();

        var stream = await storage.OpenReadAsync(NewKey(), TestContext.Current.CancellationToken);

        Assert.Null(stream);
    }

    [Fact]
    public async Task PutAsync_Stream_OverwritesExistingKey()
    {
        var storage = RequireStorage();
        var key = NewKey();
        await storage.PutAsync(
            new StoredObject(key, [1, 2], "text/plain", SizeBytes: 2),
            TestContext.Current.CancellationToken);

        await storage.PutAsync(
            new MemoryStream([9, 9, 9, 9]),
            key,
            "application/octet-stream",
            sizeBytes: 4,
            cancellationToken: TestContext.Current.CancellationToken);

        var loaded = await storage.GetAsync(key, TestContext.Current.CancellationToken);

        Assert.NotNull(loaded);
        Assert.Equal([9, 9, 9, 9], loaded.Content);
        Assert.Equal("application/octet-stream", loaded.ContentType);
    }

    [Fact]
    public async Task PutAsync_Stream_WithCancelledToken_ThrowsAndStoresNothing()
    {
        var storage = RequireStorage();
        var key = NewKey();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => storage.PutAsync(
            new MemoryStream([1, 2, 3]),
            key,
            "text/plain",
            sizeBytes: 3,
            cancellationToken: cts.Token));

        Assert.Null(await storage.GetAsync(key, TestContext.Current.CancellationToken));
        Assert.DoesNotContain(key, await storage.ListAsync(null, TestContext.Current.CancellationToken));
    }

    private static string NewKey(string suffix = "obj") => $"contract/{Guid.NewGuid():N}/{suffix}.bin";

    private IObjectStorage RequireStorage()
    {
        if (_storage is null)
        {
            Assert.Skip(UnavailableReason);
        }

        return _storage;
    }
    [Fact]
    public async Task GetInfoAsync_ReturnsContentTypeSizeAndFileName()
    {
        var storage = RequireStorage();
        var key = NewKey();
        await storage.PutAsync(
            new StoredObject(key, [1, 2, 3, 4, 5], "video/mp4", SizeBytes: 5, FileName: "clip.mp4"),
            TestContext.Current.CancellationToken);

        var info = await storage.GetInfoAsync(key, TestContext.Current.CancellationToken);

        Assert.NotNull(info);
        Assert.Equal(key, info.Key);
        Assert.Equal("video/mp4", info.ContentType);
        Assert.Equal(5, info.SizeBytes);
        Assert.Equal("clip.mp4", info.FileName);
    }

    [Fact]
    public async Task GetInfoAsync_ForAMissingKey_ReturnsNull()
    {
        var storage = RequireStorage();

        var info = await storage.GetInfoAsync(NewKey(), TestContext.Current.CancellationToken);

        Assert.Null(info);
    }
    [Fact]
    public async Task GetStatisticsAsync_FilesAndBytesEqualWhatWasWritten()
    {
        var storage = RequireStorage();
        var statistics = storage is Lari.AI.Storage.Infrastructure.PrefixedObjectStorage prefixed
            ? prefixed.Statistics
            : storage as IObjectStorageStatistics;
        if (statistics is null)
        {
            Assert.Skip("This provider does not report statistics.");
        }

        var prefix = $"stats/{Guid.NewGuid():N}/";
        foreach (var size in new[] { 3, 5, 7 })
        {
            await storage.PutAsync(
                new StoredObject($"{prefix}{size}.bin", new byte[size], "application/octet-stream", SizeBytes: size),
                TestContext.Current.CancellationToken);
        }

        var counted = await statistics.GetStatisticsAsync(prefix, 1000, TestContext.Current.CancellationToken);
        var capped = await statistics.GetStatisticsAsync(prefix, 2, TestContext.Current.CancellationToken);

        Assert.Equal(new ObjectStorageStatistics(3, 15, Truncated: false), counted);
        Assert.True(capped.Truncated);
        Assert.Equal(2, capped.Files);
    }
}
