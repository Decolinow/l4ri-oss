using Lari.AI.Social.Domain;
using Lari.AI.Social.TikTok.Application;
using Lari.AI.Social.TikTok.Ports;
using Lari.AI.Social.TikTok.Tests.Infrastructure;
using Lari.AI.Storage.Domain;
using Xunit;

namespace Lari.AI.Social.TikTok.Tests.Application;

public sealed class TikTokContentPublishingAdapterTests
{
    private sealed class FakeTikTokClient : ITikTokClient
    {
        public bool WasCalled { get; private set; }
        public byte[]? ReceivedBytes { get; private set; }
        public string? ReceivedContentType { get; private set; }

        public long ReceivedLength { get; private set; }

        public Task<PublishResult> PublishVideoAsync(
            PublishableContent content, Stream video, long videoLength, string videoContentType, string idempotencyKey, CancellationToken cancellationToken)
        {
            WasCalled = true;
            using var buffer = new MemoryStream();
            video.CopyTo(buffer);
            ReceivedBytes = buffer.ToArray();
            ReceivedLength = videoLength;
            ReceivedContentType = videoContentType;
            return Task.FromResult(PublishResult.Success("pub-1"));
        }

        public Task<Lari.AI.Social.TikTok.Domain.TikTokCreatorInfo?> QueryCreatorInfoAsync(
            PublishableContent content, CancellationToken cancellationToken)
            => Task.FromResult<Lari.AI.Social.TikTok.Domain.TikTokCreatorInfo?>(null);
    }

    [Fact]
    public async Task PublishAsync_ForUnsupportedChannel_ReturnsFailureWithoutCallingClient()
    {
        var client = new FakeTikTokClient();
        var storage = new InMemoryObjectStorage();
        var adapter = new TikTokContentPublishingAdapter(client, new RecordingStorageUsageResolver(("tenant-a", storage)));
        var content = new PublishableContent("linkedin", "Caption", ["video-1"], TenantId: "tenant-a", IdempotencyKey: "k1");

        var result = await adapter.PublishAsync(content, CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal("unsupported_channel", result.ErrorCode);
        Assert.False(client.WasCalled);
    }

    [Fact]
    public async Task PublishAsync_WithNoMedia_ReturnsInvalidAssetWithoutCallingClient()
    {
        var client = new FakeTikTokClient();
        var storage = new InMemoryObjectStorage();
        var adapter = new TikTokContentPublishingAdapter(client, new RecordingStorageUsageResolver(("tenant-a", storage)));
        var content = new PublishableContent("tiktok", "Caption", [], TenantId: "tenant-a", IdempotencyKey: "k1");

        var result = await adapter.PublishAsync(content, CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal("invalid_asset", result.ErrorCode);
        Assert.False(client.WasCalled);
    }

    [Fact]
    public async Task PublishAsync_WhenAssetIsNotAVideo_ReturnsInvalidAssetWithoutCallingClient()
    {
        var client = new FakeTikTokClient();
        var storage = new InMemoryObjectStorage();
        await storage.PutAsync(new StoredObject("video-1", [1, 2, 3], "image/png", 3), CancellationToken.None);
        var adapter = new TikTokContentPublishingAdapter(client, new RecordingStorageUsageResolver(("tenant-a", storage)));
        var content = new PublishableContent("tiktok", "Caption", ["video-1"], TenantId: "tenant-a", IdempotencyKey: "k1");

        var result = await adapter.PublishAsync(content, CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal("invalid_asset", result.ErrorCode);
        Assert.False(client.WasCalled);
    }

    [Fact]
    public async Task PublishAsync_WhenAssetIsMissingFromStorage_ReturnsAssetNotFound()
    {
        var client = new FakeTikTokClient();
        var storage = new InMemoryObjectStorage();
        var adapter = new TikTokContentPublishingAdapter(client, new RecordingStorageUsageResolver(("tenant-a", storage)));
        var content = new PublishableContent("tiktok", "Caption", ["missing-video"], TenantId: "tenant-a", IdempotencyKey: "k1");

        var result = await adapter.PublishAsync(content, CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal("asset_not_found", result.ErrorCode);
        Assert.False(client.WasCalled);
    }

    [Fact]
    public async Task PublishAsync_WithValidVideoAsset_CallsClientWithStoredBytesAndReturnsSuccess()
    {
        var client = new FakeTikTokClient();
        var storage = new InMemoryObjectStorage();
        var videoBytes = new byte[] { 1, 2, 3, 4 };
        await storage.PutAsync(new StoredObject("video-1", videoBytes, "video/mp4", videoBytes.Length), CancellationToken.None);
        var adapter = new TikTokContentPublishingAdapter(client, new RecordingStorageUsageResolver(("tenant-a", storage)));
        var content = new PublishableContent("tiktok", "Caption", ["video-1"], TenantId: "tenant-a", IdempotencyKey: "k1");

        var result = await adapter.PublishAsync(content, CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Equal("pub-1", result.ExternalPostId);
        Assert.True(client.WasCalled);
        Assert.Equal(videoBytes, client.ReceivedBytes);
        Assert.Equal("video/mp4", client.ReceivedContentType);
    }

    [Fact]
    public async Task PublishAsync_ReadsTheAssetFromTheTenantsStorage()
    {
        var client = new FakeTikTokClient();
        var tenantAStorage = new InMemoryObjectStorage();
        var tenantBStorage = new InMemoryObjectStorage();
        await tenantAStorage.PutAsync(new StoredObject("video-1", [1, 2, 3], "video/mp4", 3), CancellationToken.None);
        var resolver = new RecordingStorageUsageResolver(("tenant-a", tenantAStorage), ("tenant-b", tenantBStorage));
        var adapter = new TikTokContentPublishingAdapter(client, resolver);

        var other = await adapter.PublishAsync(
            new PublishableContent("tiktok", "Caption", ["video-1"], TenantId: "tenant-b", IdempotencyKey: "k1"), CancellationToken.None);
        var owner = await adapter.PublishAsync(
            new PublishableContent("tiktok", "Caption", ["video-1"], TenantId: "tenant-a", IdempotencyKey: "k1"), CancellationToken.None);

        Assert.False(other.IsSuccess);
        Assert.Equal("asset_not_found", other.ErrorCode);
        Assert.True(owner.IsSuccess);
        Assert.Equal([("social-media", "tenant-b"), ("social-media", "tenant-a")], resolver.Requests);
    }

    [Fact]
    public async Task PublishAsync_WithoutATenant_ReturnsTenantRequiredWithoutCallingClient()
    {
        var client = new FakeTikTokClient();
        var storage = new InMemoryObjectStorage();
        await storage.PutAsync(new StoredObject("video-1", [1, 2, 3], "video/mp4", 3), CancellationToken.None);
        var resolver = new RecordingStorageUsageResolver(("tenant-a", storage));
        var adapter = new TikTokContentPublishingAdapter(client, resolver);

        var result = await adapter.PublishAsync(
            new PublishableContent("tiktok", "Caption", ["video-1"], TenantId: null), CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal("tenant_required", result.ErrorCode);
        Assert.False(client.WasCalled);
        Assert.Empty(resolver.Requests);
    }
    [Fact]
    public async Task PublishAsync_DoesNotLoadTheVideoIntoMemory()
    {
        var client = new FakeTikTokClient();
        var storage = new GetThrowsObjectStorage();
        storage.Add("video-1", [1, 2, 3, 4], "video/mp4");
        var adapter = new TikTokContentPublishingAdapter(client, new RecordingStorageUsageResolver(("tenant-a", storage)));
        var content = new PublishableContent("tiktok", "Caption", ["video-1"], TenantId: "tenant-a", IdempotencyKey: "k1");

        var result = await adapter.PublishAsync(content, CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Equal([1, 2, 3, 4], client.ReceivedBytes);
        Assert.Equal(4, client.ReceivedLength);
        Assert.Equal("video/mp4", client.ReceivedContentType);
    }
    [Fact]
    public async Task PublishAsync_WithoutAnIdempotencyKey_FailsBeforeCallingTheClient()
    {
        var client = new FakeTikTokClient();
        var storage = new InMemoryObjectStorage();
        await storage.PutAsync(new StoredObject("video-1", [1, 2, 3], "video/mp4", 3), CancellationToken.None);
        var adapter = new TikTokContentPublishingAdapter(client, new RecordingStorageUsageResolver(("tenant-a", storage)));
        var content = new PublishableContent("tiktok", "Caption", ["video-1"], TenantId: "tenant-a");

        var result = await adapter.PublishAsync(content, CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal("missing_idempotency_key", result.ErrorCode);
        Assert.False(client.WasCalled);
    }
}
