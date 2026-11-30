using Lari.AI.Social.Domain;
using Lari.AI.Social.YouTube.Application;
using Lari.AI.Social.YouTube.Ports;
using Lari.AI.Social.YouTube.Tests.Infrastructure;
using Lari.AI.Storage.Domain;
using Xunit;

namespace Lari.AI.Social.YouTube.Tests.Application;

public sealed class YouTubeContentPublishingAdapterTests
{
    private sealed class FakeYouTubeUploadClient : IYouTubeUploadClient
    {
        public bool WasCalled { get; private set; }
        public byte[]? ReceivedBytes { get; private set; }
        public string? ReceivedContentType { get; private set; }

        public long ReceivedLength { get; private set; }

        public Task<PublishResult> UploadVideoAsync(
            PublishableContent content, Stream video, long videoLength, string videoContentType, string idempotencyKey, CancellationToken cancellationToken)
        {
            WasCalled = true;
            using var buffer = new MemoryStream();
            video.CopyTo(buffer);
            ReceivedBytes = buffer.ToArray();
            ReceivedLength = videoLength;
            ReceivedContentType = videoContentType;
            return Task.FromResult(PublishResult.Success("vid-1"));
        }
    }

    [Fact]
    public async Task PublishAsync_ForUnsupportedChannel_ReturnsFailureWithoutCallingClient()
    {
        var client = new FakeYouTubeUploadClient();
        var storage = new InMemoryObjectStorage();
        var adapter = new YouTubeContentPublishingAdapter(client, new RecordingStorageUsageResolver(("tenant-a", storage)));
        var content = new PublishableContent("tiktok", "Caption", ["video-1"], TenantId: "tenant-a", IdempotencyKey: "k1");

        var result = await adapter.PublishAsync(content, CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal("unsupported_channel", result.ErrorCode);
        Assert.False(client.WasCalled);
    }

    [Fact]
    public async Task PublishAsync_WithNoMedia_ReturnsInvalidAssetWithoutCallingClient()
    {
        var client = new FakeYouTubeUploadClient();
        var storage = new InMemoryObjectStorage();
        var adapter = new YouTubeContentPublishingAdapter(client, new RecordingStorageUsageResolver(("tenant-a", storage)));
        var content = new PublishableContent("youtube", "Caption", [], TenantId: "tenant-a", IdempotencyKey: "k1");

        var result = await adapter.PublishAsync(content, CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal("invalid_asset", result.ErrorCode);
        Assert.False(client.WasCalled);
    }

    [Fact]
    public async Task PublishAsync_WhenAssetIsNotAVideo_ReturnsInvalidAssetWithoutCallingClient()
    {
        var client = new FakeYouTubeUploadClient();
        var storage = new InMemoryObjectStorage();
        await storage.PutAsync(new StoredObject("video-1", [1, 2, 3], "image/png", 3), CancellationToken.None);
        var adapter = new YouTubeContentPublishingAdapter(client, new RecordingStorageUsageResolver(("tenant-a", storage)));
        var content = new PublishableContent("youtube", "Caption", ["video-1"], TenantId: "tenant-a", IdempotencyKey: "k1");

        var result = await adapter.PublishAsync(content, CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal("invalid_asset", result.ErrorCode);
        Assert.False(client.WasCalled);
    }

    [Fact]
    public async Task PublishAsync_WhenAssetIsMissingFromStorage_ReturnsAssetNotFound()
    {
        var client = new FakeYouTubeUploadClient();
        var storage = new InMemoryObjectStorage();
        var adapter = new YouTubeContentPublishingAdapter(client, new RecordingStorageUsageResolver(("tenant-a", storage)));
        var content = new PublishableContent("youtube", "Caption", ["missing-video"], TenantId: "tenant-a", IdempotencyKey: "k1");

        var result = await adapter.PublishAsync(content, CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal("asset_not_found", result.ErrorCode);
        Assert.False(client.WasCalled);
    }

    [Fact]
    public async Task PublishAsync_WithValidVideoAsset_CallsClientWithStoredBytesAndReturnsSuccess()
    {
        var client = new FakeYouTubeUploadClient();
        var storage = new InMemoryObjectStorage();
        var videoBytes = new byte[] { 1, 2, 3, 4 };
        await storage.PutAsync(new StoredObject("video-1", videoBytes, "video/mp4", videoBytes.Length), CancellationToken.None);
        var adapter = new YouTubeContentPublishingAdapter(client, new RecordingStorageUsageResolver(("tenant-a", storage)));
        var content = new PublishableContent("youtube", "Caption", ["video-1"], TenantId: "tenant-a", IdempotencyKey: "k1");

        var result = await adapter.PublishAsync(content, CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Equal("vid-1", result.ExternalPostId);
        Assert.True(client.WasCalled);
        Assert.Equal(videoBytes, client.ReceivedBytes);
        Assert.Equal("video/mp4", client.ReceivedContentType);
    }

    [Fact]
    public async Task PublishAsync_ReadsTheAssetFromTheTenantsStorage()
    {
        var client = new FakeYouTubeUploadClient();
        var tenantAStorage = new InMemoryObjectStorage();
        var tenantBStorage = new InMemoryObjectStorage();
        await tenantAStorage.PutAsync(new StoredObject("video-1", [1, 2, 3], "video/mp4", 3), CancellationToken.None);
        var resolver = new RecordingStorageUsageResolver(("tenant-a", tenantAStorage), ("tenant-b", tenantBStorage));
        var adapter = new YouTubeContentPublishingAdapter(client, resolver);

        var other = await adapter.PublishAsync(
            new PublishableContent("youtube", "Caption", ["video-1"], TenantId: "tenant-b", IdempotencyKey: "k1"), CancellationToken.None);
        var owner = await adapter.PublishAsync(
            new PublishableContent("youtube", "Caption", ["video-1"], TenantId: "tenant-a", IdempotencyKey: "k1"), CancellationToken.None);

        Assert.False(other.IsSuccess);
        Assert.Equal("asset_not_found", other.ErrorCode);
        Assert.True(owner.IsSuccess);
        Assert.Equal([("social-media", "tenant-b"), ("social-media", "tenant-a")], resolver.Requests);
    }

    [Fact]
    public async Task PublishAsync_WithoutATenant_ReturnsTenantRequiredWithoutCallingClient()
    {
        var client = new FakeYouTubeUploadClient();
        var storage = new InMemoryObjectStorage();
        await storage.PutAsync(new StoredObject("video-1", [1, 2, 3], "video/mp4", 3), CancellationToken.None);
        var resolver = new RecordingStorageUsageResolver(("tenant-a", storage));
        var adapter = new YouTubeContentPublishingAdapter(client, resolver);

        var result = await adapter.PublishAsync(
            new PublishableContent("youtube", "Caption", ["video-1"], TenantId: null), CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal("tenant_required", result.ErrorCode);
        Assert.False(client.WasCalled);
        Assert.Empty(resolver.Requests);
    }
    [Fact]
    public async Task PublishAsync_DoesNotLoadTheVideoIntoMemory()
    {
        var client = new FakeYouTubeUploadClient();
        var storage = new GetThrowsObjectStorage();
        storage.Add("video-1", [1, 2, 3, 4], "video/mp4");
        var adapter = new YouTubeContentPublishingAdapter(client, new RecordingStorageUsageResolver(("tenant-a", storage)));
        var content = new PublishableContent("youtube", "Caption", ["video-1"], TenantId: "tenant-a", IdempotencyKey: "k1");

        var result = await adapter.PublishAsync(content, CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Equal([1, 2, 3, 4], client.ReceivedBytes);
        Assert.Equal(4, client.ReceivedLength);
    }
    [Fact]
    public async Task PublishAsync_WithoutAnIdempotencyKey_FailsBeforeCallingTheClient()
    {
        var client = new FakeYouTubeUploadClient();
        var storage = new InMemoryObjectStorage();
        await storage.PutAsync(new StoredObject("video-1", [1, 2, 3], "video/mp4", 3), CancellationToken.None);
        var adapter = new YouTubeContentPublishingAdapter(client, new RecordingStorageUsageResolver(("tenant-a", storage)));
        var content = new PublishableContent("youtube", "Caption", ["video-1"], TenantId: "tenant-a");

        var result = await adapter.PublishAsync(content, CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal("missing_idempotency_key", result.ErrorCode);
        Assert.False(client.WasCalled);
    }
}
