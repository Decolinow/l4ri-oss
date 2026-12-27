using System.Collections.Concurrent;
using Lari.AI.Social.Domain;
using Lari.AI.Social.Meta.Application;
using Lari.AI.Social.Meta.Ports;
using Lari.AI.Storage.Domain;
using Lari.AI.Storage.Ports;
using Xunit;

namespace Lari.AI.Social.Meta.Tests.Application;

public sealed class InstagramContentPublishingAdapterTests
{
    private sealed class FakeInstagramClient : IInstagramClient
    {
        public bool WasCalled { get; private set; }
        public string? ReceivedMediaUrl { get; private set; }
        public bool ReceivedIsVideo { get; private set; }
        public string? ReceivedCoverUrl { get; private set; }
        public IReadOnlyList<InstagramMediaItem>? ReceivedMedia { get; private set; }

        public Task<PublishResult> PublishAsync(PublishableContent content, string mediaUrl, bool isVideo, string idempotencyKey, string? coverUrl, CancellationToken cancellationToken)
        {
            WasCalled = true;
            ReceivedMediaUrl = mediaUrl;
            ReceivedIsVideo = isVideo;
            ReceivedCoverUrl = coverUrl;
            return Task.FromResult(PublishResult.Success("17900000000000001"));
        }

        public Task<PublishResult> PublishAsync(PublishableContent content, IReadOnlyList<InstagramMediaItem> media, string idempotencyKey, string? coverUrl, CancellationToken cancellationToken)
        {
            ReceivedMedia = media;
            ReceivedCoverUrl = coverUrl;
            if (media.Count == 1)
            {
                ReceivedMediaUrl = media[0].PublicUrl;
                ReceivedIsVideo = media[0].IsVideo;
            }

            WasCalled = true;
            return Task.FromResult(PublishResult.Success("17900000000000001"));
        }
    }

    /// <summary>In-memory <see cref="IObjectStorage"/> fake with a settable public-URL result, to exercise both branches of the optional public-URL capability.</summary>
    private sealed class FakeObjectStorage : IObjectStorage
    {
        private readonly ConcurrentDictionary<string, StoredObject> _objects = new();
        public string? PublicUrlToReturn { get; set; }
        public Dictionary<string, string?> PublicUrlOverrides { get; } = [];

        public string ProviderName => "fake";

        public Task<string> PutAsync(StoredObject obj, CancellationToken cancellationToken = default)
        {
            _objects[obj.Key] = obj;
            return Task.FromResult(obj.Key);
        }

        public Task<StoredObject?> GetAsync(string key, CancellationToken cancellationToken = default)
        {
            _objects.TryGetValue(key, out var obj);
            return Task.FromResult(obj);
        }

        public Task<bool> DeleteAsync(string key, CancellationToken cancellationToken = default) => Task.FromResult(_objects.TryRemove(key, out _));

        public Task<bool> ExistsAsync(string key, CancellationToken cancellationToken = default) => Task.FromResult(_objects.ContainsKey(key));

        public Task<IReadOnlyCollection<string>> ListAsync(string? prefix = null, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyCollection<string>>(_objects.Keys.ToList());

        public Task<string?> TryGetPublicUrlAsync(string key, TimeSpan expiresIn, CancellationToken cancellationToken = default)
            => Task.FromResult(PublicUrlOverrides.TryGetValue(key, out var url) ? url : PublicUrlToReturn);
    }

    [Fact]
    public async Task PublishAsync_ForUnsupportedChannel_ReturnsFailureWithoutCallingClient()
    {
        var client = new FakeInstagramClient();
        var storage = new FakeObjectStorage();
        var adapter = new InstagramContentPublishingAdapter(client, new RecordingStorageUsageResolver(("tenant-a", storage)));
        var content = new PublishableContent("tiktok", "Caption", ["asset-1"], TenantId: "tenant-a", IdempotencyKey: "k1");

        var result = await adapter.PublishAsync(content, CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal("unsupported_channel", result.ErrorCode);
        Assert.False(client.WasCalled);
    }

    [Fact]
    public async Task PublishAsync_WithNoMedia_ReturnsInvalidAssetWithoutCallingClient()
    {
        var client = new FakeInstagramClient();
        var storage = new FakeObjectStorage();
        var adapter = new InstagramContentPublishingAdapter(client, new RecordingStorageUsageResolver(("tenant-a", storage)));
        var content = new PublishableContent("instagram", "Caption", [], TenantId: "tenant-a", IdempotencyKey: "k1");

        var result = await adapter.PublishAsync(content, CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal("invalid_asset", result.ErrorCode);
        Assert.False(client.WasCalled);
    }

    [Fact]
    public async Task PublishAsync_WhenAssetIsMissingFromStorage_ReturnsAssetNotFound()
    {
        var client = new FakeInstagramClient();
        var storage = new FakeObjectStorage();
        var adapter = new InstagramContentPublishingAdapter(client, new RecordingStorageUsageResolver(("tenant-a", storage)));
        var content = new PublishableContent("instagram", "Caption", ["missing-asset"], TenantId: "tenant-a", IdempotencyKey: "k1");

        var result = await adapter.PublishAsync(content, CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal("asset_not_found", result.ErrorCode);
        Assert.False(client.WasCalled);
    }

    [Fact]
    public async Task PublishAsync_WhenAssetIsUnsupportedContentType_ReturnsInvalidAssetWithoutCallingClient()
    {
        var client = new FakeInstagramClient();
        var storage = new FakeObjectStorage();
        await storage.PutAsync(new StoredObject("doc-1", [1, 2, 3], "application/pdf", 3), CancellationToken.None);
        var adapter = new InstagramContentPublishingAdapter(client, new RecordingStorageUsageResolver(("tenant-a", storage)));
        var content = new PublishableContent("instagram", "Caption", ["doc-1"], TenantId: "tenant-a", IdempotencyKey: "k1");

        var result = await adapter.PublishAsync(content, CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal("invalid_asset", result.ErrorCode);
        Assert.False(client.WasCalled);
    }

    [Fact]
    public async Task PublishAsync_WhenImageIsPng_ReturnsInvalidAssetWithoutCallingClient()
    {
        var client = new FakeInstagramClient();
        var storage = new FakeObjectStorage { PublicUrlToReturn = "https://cdn.example/image-1.png" };
        await storage.PutAsync(new StoredObject("image-1", [1, 2, 3], "image/png", 3), CancellationToken.None);
        var adapter = new InstagramContentPublishingAdapter(client, new RecordingStorageUsageResolver(("tenant-a", storage)));
        var content = new PublishableContent("instagram", "Caption", ["image-1"], TenantId: "tenant-a", IdempotencyKey: "k1");

        var result = await adapter.PublishAsync(content, CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal("invalid_asset", result.ErrorCode);
        Assert.False(client.WasCalled);
    }

    [Fact]
    public async Task PublishAsync_WhenStorageCannotProducePublicUrl_ReturnsPublicUrlUnsupportedWithoutCallingClient()
    {
        var client = new FakeInstagramClient();
        var storage = new FakeObjectStorage { PublicUrlToReturn = null };
        await storage.PutAsync(new StoredObject("image-1", [1, 2, 3], "image/jpeg", 3), CancellationToken.None);
        var adapter = new InstagramContentPublishingAdapter(client, new RecordingStorageUsageResolver(("tenant-a", storage)));
        var content = new PublishableContent("instagram", "Caption", ["image-1"], TenantId: "tenant-a", IdempotencyKey: "k1");

        var result = await adapter.PublishAsync(content, CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal("public_url_unsupported", result.ErrorCode);
        Assert.False(client.WasCalled);
    }

    [Fact]
    public async Task PublishAsync_WithValidImageAndPublicUrl_CallsClientWithUrlAndReturnsSuccess()
    {
        var client = new FakeInstagramClient();
        var storage = new FakeObjectStorage { PublicUrlToReturn = "https://cdn.example/image-1.jpg" };
        await storage.PutAsync(new StoredObject("image-1", [1, 2, 3], "image/jpeg", 3), CancellationToken.None);
        var adapter = new InstagramContentPublishingAdapter(client, new RecordingStorageUsageResolver(("tenant-a", storage)));
        var content = new PublishableContent("instagram", "Caption", ["image-1"], TenantId: "tenant-a", IdempotencyKey: "k1");

        var result = await adapter.PublishAsync(content, CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Equal("17900000000000001", result.ExternalPostId);
        Assert.True(client.WasCalled);
        Assert.Equal("https://cdn.example/image-1.jpg", client.ReceivedMediaUrl);
        Assert.False(client.ReceivedIsVideo);
    }

    [Fact]
    public async Task PublishAsync_WithCarousel_ResolvesEveryOrderedAssetAndPassesMediaTypesToClient()
    {
        var client = new FakeInstagramClient();
        var storage = new FakeObjectStorage();
        foreach (var (key, contentType) in new[] { ("look-1", "image/jpeg"), ("look-2", "video/mp4"), ("look-3", "image/jpeg") })
        {
            storage.PublicUrlOverrides[key] = $"https://cdn.example/{key}";
            await storage.PutAsync(new StoredObject(key, [1, 2, 3], contentType, 3), CancellationToken.None);
        }

        var adapter = new InstagramContentPublishingAdapter(client, new RecordingStorageUsageResolver(("tenant-a", storage)));
        var content = new PublishableContent("instagram", "Three ways to style it", ["look-1", "look-2", "look-3"], TenantId: "tenant-a", IdempotencyKey: "k1");

        var result = await adapter.PublishAsync(content, CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Equal(
            [new InstagramMediaItem("https://cdn.example/look-1", false), new InstagramMediaItem("https://cdn.example/look-2", true), new InstagramMediaItem("https://cdn.example/look-3", false)],
            client.ReceivedMedia);
        Assert.Null(client.ReceivedCoverUrl);
    }

    [Fact]
    public async Task PublishAsync_WithCarouselMissingOneAsset_FailsWithoutCallingClient()
    {
        var client = new FakeInstagramClient();
        var storage = new FakeObjectStorage { PublicUrlToReturn = "https://cdn.example/look-1.jpg" };
        await storage.PutAsync(new StoredObject("look-1", [1, 2, 3], "image/jpeg", 3), CancellationToken.None);
        var adapter = new InstagramContentPublishingAdapter(client, new RecordingStorageUsageResolver(("tenant-a", storage)));
        var content = new PublishableContent("instagram", "Caption", ["look-1", "missing-look"], TenantId: "tenant-a", IdempotencyKey: "k1");

        var result = await adapter.PublishAsync(content, CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal("asset_not_found", result.ErrorCode);
        Assert.False(client.WasCalled);
    }

    [Fact]
    public async Task PublishAsync_WithValidVideo_ClassifiesAsVideo()
    {
        var client = new FakeInstagramClient();
        var storage = new FakeObjectStorage { PublicUrlToReturn = "https://cdn.example/clip-1.mp4" };
        await storage.PutAsync(new StoredObject("clip-1", [1, 2, 3], "video/mp4", 3), CancellationToken.None);
        var adapter = new InstagramContentPublishingAdapter(client, new RecordingStorageUsageResolver(("tenant-a", storage)));
        var content = new PublishableContent("instagram", "Caption", ["clip-1"], TenantId: "tenant-a", IdempotencyKey: "k1");

        var result = await adapter.PublishAsync(content, CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.True(client.ReceivedIsVideo);
    }

    [Fact]
    public async Task PublishAsync_ReadsTheAssetFromTheTenantsStorage()
    {
        var client = new FakeInstagramClient();
        var tenantAStorage = new FakeObjectStorage() { PublicUrlToReturn = "https://cdn.example/x" };
        var tenantBStorage = new FakeObjectStorage() { PublicUrlToReturn = "https://cdn.example/x" };
        await tenantAStorage.PutAsync(new StoredObject("image-1", [1, 2, 3], "image/jpeg", 3), CancellationToken.None);
        var resolver = new RecordingStorageUsageResolver(("tenant-a", tenantAStorage), ("tenant-b", tenantBStorage));
        var adapter = new InstagramContentPublishingAdapter(client, resolver);

        var other = await adapter.PublishAsync(
            new PublishableContent("instagram", "Caption", ["image-1"], TenantId: "tenant-b", IdempotencyKey: "k1"), CancellationToken.None);
        var owner = await adapter.PublishAsync(
            new PublishableContent("instagram", "Caption", ["image-1"], TenantId: "tenant-a", IdempotencyKey: "k1"), CancellationToken.None);

        Assert.False(other.IsSuccess);
        Assert.Equal("asset_not_found", other.ErrorCode);
        Assert.True(owner.IsSuccess);
        Assert.Equal([("social-media", "tenant-b"), ("social-media", "tenant-a")], resolver.Requests);
    }

    [Fact]
    public async Task PublishAsync_WithoutATenant_ReturnsTenantRequiredWithoutCallingClient()
    {
        var client = new FakeInstagramClient();
        var storage = new FakeObjectStorage() { PublicUrlToReturn = "https://cdn.example/x" };
        await storage.PutAsync(new StoredObject("image-1", [1, 2, 3], "image/jpeg", 3), CancellationToken.None);
        var resolver = new RecordingStorageUsageResolver(("tenant-a", storage));
        var adapter = new InstagramContentPublishingAdapter(client, resolver);

        var result = await adapter.PublishAsync(
            new PublishableContent("instagram", "Caption", ["image-1"], TenantId: null), CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal("tenant_required", result.ErrorCode);
        Assert.False(client.WasCalled);
        Assert.Empty(resolver.Requests);
    }
    [Fact]
    public async Task PublishAsync_WithACoverAssetKey_PassesItsPublicUrlToTheClient()
    {
        var client = new FakeInstagramClient();
        var storage = new FakeObjectStorage { PublicUrlToReturn = "https://cdn.example/clip-1.mp4" };
        storage.PublicUrlOverrides["cover-1"] = "https://cdn.example/cover-1.jpg";
        await storage.PutAsync(new StoredObject("clip-1", [1, 2, 3], "video/mp4", 3), CancellationToken.None);
        var adapter = new InstagramContentPublishingAdapter(client, new RecordingStorageUsageResolver(("tenant-a", storage)));
        var content = new PublishableContent(
            "instagram", "Caption", ["clip-1"], TenantId: "tenant-a", IdempotencyKey: "k1",
            PlatformMetadata: new Dictionary<string, string> { [PlatformMetadataKeys.Instagram.CoverAssetKey] = "cover-1" });

        var result = await adapter.PublishAsync(content, CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Equal("https://cdn.example/cover-1.jpg", client.ReceivedCoverUrl);
    }

    [Fact]
    public async Task PublishAsync_WhenTheCoverHasNoPublicUrl_Fails()
    {
        var client = new FakeInstagramClient();
        var storage = new FakeObjectStorage { PublicUrlToReturn = "https://cdn.example/clip-1.mp4" };
        storage.PublicUrlOverrides["cover-1"] = null;
        await storage.PutAsync(new StoredObject("clip-1", [1, 2, 3], "video/mp4", 3), CancellationToken.None);
        var adapter = new InstagramContentPublishingAdapter(client, new RecordingStorageUsageResolver(("tenant-a", storage)));
        var content = new PublishableContent(
            "instagram", "Caption", ["clip-1"], TenantId: "tenant-a", IdempotencyKey: "k1",
            PlatformMetadata: new Dictionary<string, string> { [PlatformMetadataKeys.Instagram.CoverAssetKey] = "cover-1" });

        var result = await adapter.PublishAsync(content, CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal("public_url_unsupported", result.ErrorCode);
        Assert.False(client.WasCalled);
    }

    [Fact]
    public async Task PublishAsync_ForAnImage_IgnoresTheCoverAssetKey()
    {
        var client = new FakeInstagramClient();
        var storage = new FakeObjectStorage { PublicUrlToReturn = "https://cdn.example/image-1.jpg" };
        await storage.PutAsync(new StoredObject("image-1", [1, 2, 3], "image/jpeg", 3), CancellationToken.None);
        var adapter = new InstagramContentPublishingAdapter(client, new RecordingStorageUsageResolver(("tenant-a", storage)));
        var content = new PublishableContent(
            "instagram", "Caption", ["image-1"], TenantId: "tenant-a", IdempotencyKey: "k1",
            PlatformMetadata: new Dictionary<string, string> { [PlatformMetadataKeys.Instagram.CoverAssetKey] = "cover-1" });

        var result = await adapter.PublishAsync(content, CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Null(client.ReceivedCoverUrl);
    }
    [Fact]
    public async Task PublishAsync_WithoutAnIdempotencyKey_FailsBeforeCallingTheClient()
    {
        var client = new FakeInstagramClient();
        var storage = new FakeObjectStorage { PublicUrlToReturn = "https://cdn.example/video-1.mp4" };
        await storage.PutAsync(new StoredObject("video-1", [1, 2, 3], "video/mp4", 3), CancellationToken.None);
        var adapter = new InstagramContentPublishingAdapter(client, new RecordingStorageUsageResolver(("tenant-a", storage)));
        var content = new PublishableContent("instagram", "Caption", ["video-1"], TenantId: "tenant-a");

        var result = await adapter.PublishAsync(content, CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal("missing_idempotency_key", result.ErrorCode);
        Assert.False(client.WasCalled);
    }
    /// <summary>Storage whose whole-object read throws: only <c>GetInfoAsync</c> may be used for type and size.</summary>
    private sealed class GetThrowsObjectStorage : IObjectStorage
    {
        public string ProviderName => "get-throws";

        public Task<StoredObject?> GetAsync(string key, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("The whole object must not be loaded.");

        public Task<StoredObjectInfo?> GetInfoAsync(string key, CancellationToken cancellationToken = default)
            => Task.FromResult<StoredObjectInfo?>(new StoredObjectInfo(key, "video/mp4", 4));

        public Task<string?> TryGetPublicUrlAsync(string key, TimeSpan expiresIn, CancellationToken cancellationToken = default)
            => Task.FromResult<string?>("https://cdn.example/" + key);

        public Task<string> PutAsync(StoredObject obj, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<bool> DeleteAsync(string key, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<bool> ExistsAsync(string key, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<IReadOnlyCollection<string>> ListAsync(string? prefix = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    [Fact]
    public async Task PublishAsync_ReadsTheContentTypeWithoutDownloading()
    {
        var client = new FakeInstagramClient();
        var adapter = new InstagramContentPublishingAdapter(
            client, new RecordingStorageUsageResolver(("tenant-a", new GetThrowsObjectStorage())));
        var content = new PublishableContent("instagram", "Caption", ["clip-1"], TenantId: "tenant-a", IdempotencyKey: "k1");

        var result = await adapter.PublishAsync(content, CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.True(client.ReceivedIsVideo);
        Assert.Equal("https://cdn.example/clip-1", client.ReceivedMediaUrl);
    }
}
