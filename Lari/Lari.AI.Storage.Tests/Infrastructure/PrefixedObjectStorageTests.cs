using Lari.AI.Storage.Domain;
using Lari.AI.Storage.Infrastructure;
using Lari.AI.Storage.Ports;
using Lari.AI.Storage.Tests.Support;
using Xunit;

namespace Lari.AI.Storage.Tests.Infrastructure;

public sealed class PrefixedObjectStorageTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static StoredObject Obj(string key, params byte[] content)
        => new(key, content, "application/octet-stream", content.Length, "f.bin");

    [Fact]
    public async Task PutAsync_ReturnsTheLogicalKey_AndStoresUnderThePrefix()
    {
        var inner = new InMemoryObjectStorage("storage-local");
        var storage = new PrefixedObjectStorage(inner, "lari/prod");

        var key = await storage.PutAsync(Obj("a/b.bin", 1), Ct);

        Assert.Equal("a/b.bin", key);
        Assert.True(await inner.ExistsAsync("lari/prod/a/b.bin", Ct));
        Assert.False(await inner.ExistsAsync("a/b.bin", Ct));
    }

    [Fact]
    public async Task OpenReadAsync_WithARange_ReadsThatRangeUnderThePrefix()
    {
        var inner = new InMemoryObjectStorage("storage-local");
        var storage = new PrefixedObjectStorage(inner, "lari/prod");
        await storage.PutAsync(Obj("a/b.bin", 1, 2, 3, 4, 5), Ct);

        await using var range = await storage.OpenReadAsync("a/b.bin", 1, 3, Ct);
        await using var tail = await storage.OpenReadAsync("a/b.bin", 3, null, Ct);

        Assert.Equal([2, 3, 4], await ReadAllAsync(range!));
        Assert.Equal([4, 5], await ReadAllAsync(tail!));
        Assert.Null(await storage.OpenReadAsync("a/missing.bin", 1, 3, Ct));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => storage.OpenReadAsync("a/b.bin", -1, null, Ct));
    }

    private static async Task<byte[]> ReadAllAsync(Stream stream)
    {
        using var copy = new MemoryStream();
        await stream.CopyToAsync(copy, Ct);
        return copy.ToArray();
    }

    [Fact]
    public async Task GetAsync_ReturnsTheLogicalKey()
    {
        var inner = new InMemoryObjectStorage("storage-local");
        var storage = new PrefixedObjectStorage(inner, "lari/prod");
        await storage.PutAsync(Obj("a/b.bin", 1, 2), Ct);

        var obj = await storage.GetAsync("a/b.bin", Ct);

        Assert.NotNull(obj);
        Assert.Equal("a/b.bin", obj.Key);
        Assert.Equal([1, 2], obj.Content);
        Assert.Null(await storage.GetAsync("missing.bin", Ct));
    }

    [Fact]
    public async Task ListAsync_ReturnsLogicalKeys_AndNeverAnObjectOutsideThePrefix()
    {
        var inner = new InMemoryObjectStorage("storage-local");
        var storage = new PrefixedObjectStorage(inner, "lari/prod");
        await storage.PutAsync(Obj("a/b.bin", 1), Ct);
        await storage.PutAsync(Obj("c.bin", 1), Ct);
        await inner.PutAsync(Obj("other/x.bin", 1), Ct);
        await inner.PutAsync(Obj("lari/production/y.bin", 1), Ct);

        Assert.Equal(["a/b.bin", "c.bin"], (await storage.ListAsync(null, Ct)).Order().ToArray());
        Assert.Equal(["a/b.bin"], await storage.ListAsync("a/", Ct));
        Assert.False(await storage.ExistsAsync("other/x.bin", Ct));
    }

    [Fact]
    public async Task ObjectOutsideThePrefix_IsNeverReadable()
    {
        var inner = new InMemoryObjectStorage("storage-local");
        await inner.PutAsync(Obj("other/x.bin", 1), Ct);
        var storage = new PrefixedObjectStorage(inner, "lari/prod");

        Assert.Null(await storage.GetAsync("other/x.bin", Ct));
        Assert.Throws<ArgumentException>(() => storage.GetAsync("../other/x.bin", Ct).GetAwaiter().GetResult());
    }

    [Fact]
    public async Task TheHiddenMarkerKey_IsNotListed_AndCannotBeWritten()
    {
        var inner = new InMemoryObjectStorage("storage-local");
        await inner.PutAsync(Obj("lari/prod/.lari-storage-layout.json", 1), Ct);
        await inner.PutAsync(Obj("lari/prod/a.bin", 1), Ct);
        var storage = new PrefixedObjectStorage(inner, "lari/prod", StorageLayoutMarker.FileName);

        Assert.Equal(["a.bin"], await storage.ListAsync(null, Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => storage.PutAsync(Obj(".lari-storage-layout.json", 9), Ct));
    }

    [Fact]
    public async Task TheMarkerIsHidden_EvenWithAnEmptyPrefix()
    {
        var inner = new InMemoryObjectStorage("storage-local");
        await inner.PutAsync(Obj(".lari-storage-layout.json", 1), Ct);
        await inner.PutAsync(Obj("a.bin", 1), Ct);
        var storage = new PrefixedObjectStorage(inner, string.Empty, StorageLayoutMarker.FileName);

        Assert.Equal(["a.bin"], await storage.ListAsync(null, Ct));
        Assert.Equal("a.bin", await storage.FindAnyObjectKeyAsync(null, Ct));
    }

    [Fact]
    public async Task StreamingPut_InfoAndOpenRead_UseTheFullKeyAndReturnLogicalKeys()
    {
        var inner = new InMemoryObjectStorage("storage-local");
        var storage = new PrefixedObjectStorage(inner, "t1");
        using var content = new MemoryStream([5, 6, 7]);

        var key = await storage.PutAsync(content, "m/v.bin", "video/mp4", 3, "v.mp4", Ct);
        var info = await storage.GetInfoAsync("m/v.bin", Ct);
        await using var read = await storage.OpenReadAsync("m/v.bin", Ct);

        Assert.Equal("m/v.bin", key);
        Assert.True(await inner.ExistsAsync("t1/m/v.bin", Ct));
        Assert.NotNull(info);
        Assert.Equal("m/v.bin", info.Key);
        Assert.Equal(3, info.SizeBytes);
        Assert.NotNull(read);
    }

    [Fact]
    public async Task DeleteAndExists_ActOnTheFullKey()
    {
        var inner = new InMemoryObjectStorage("storage-local");
        var storage = new PrefixedObjectStorage(inner, "t1");
        await storage.PutAsync(Obj("a.bin", 1), Ct);

        Assert.True(await storage.ExistsAsync("a.bin", Ct));
        Assert.True(await storage.DeleteAsync("a.bin", Ct));
        Assert.False(await inner.ExistsAsync("t1/a.bin", Ct));
    }

    [Fact]
    public async Task TryGetPublicUrlAsync_ReceivesTheFullKey()
    {
        var inner = new UrlRecordingStorage();
        var storage = new PrefixedObjectStorage(inner, "lari/prod");

        var url = await storage.TryGetPublicUrlAsync("a/b.bin", TimeSpan.FromMinutes(5), Ct);

        Assert.Equal("https://signed/lari/prod/a/b.bin", url);
    }

    [Fact]
    public async Task Layers_Compose_BasePathThenTenant()
    {
        var inner = new InMemoryObjectStorage("storage-local");
        var basePath = new PrefixedObjectStorage(inner, "lari/prod", StorageLayoutMarker.FileName);
        var tenant = new PrefixedObjectStorage(basePath, "acme");

        var key = await tenant.PutAsync(Obj("whatsapp/inbox/1", 1), Ct);

        Assert.Equal("whatsapp/inbox/1", key);
        Assert.True(await inner.ExistsAsync("lari/prod/acme/whatsapp/inbox/1", Ct));
    }

    private sealed class UrlRecordingStorage : IObjectStorage
    {
        public string ProviderName => "aws-s3";

        public Task<string> PutAsync(StoredObject obj, CancellationToken cancellationToken = default) => Task.FromResult(obj.Key);

        public Task<StoredObject?> GetAsync(string key, CancellationToken cancellationToken = default) => Task.FromResult<StoredObject?>(null);

        public Task<bool> DeleteAsync(string key, CancellationToken cancellationToken = default) => Task.FromResult(false);

        public Task<bool> ExistsAsync(string key, CancellationToken cancellationToken = default) => Task.FromResult(false);

        public Task<IReadOnlyCollection<string>> ListAsync(string? prefix = null, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyCollection<string>>([]);

        public Task<string?> TryGetPublicUrlAsync(string key, TimeSpan expiresIn, CancellationToken cancellationToken = default)
            => Task.FromResult<string?>($"https://signed/{key}");
    }
}
