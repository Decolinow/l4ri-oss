using Lari.AI.Social.Domain;
using Lari.AI.Social.Meta.Application;
using Lari.AI.Social.Meta.Ports;
using Xunit;

namespace Lari.AI.Social.Meta.Tests.Application;

public sealed class MetaContentPublishingAdapterTests
{
    private sealed class CapturingMetaGraphClient : IMetaGraphClient
    {
        public List<string> IdempotencyKeys { get; } = [];

        public Task<PublishResult> PublishAsync(
            PublishableContent content, string idempotencyKey, CancellationToken cancellationToken)
        {
            IdempotencyKeys.Add(idempotencyKey);
            return Task.FromResult(PublishResult.Success("post-1"));
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task PublishAsync_WithoutIdempotencyKey_FailsWithMissingIdempotencyKey(string? key)
    {
        var client = new CapturingMetaGraphClient();
        var adapter = new MetaContentPublishingAdapter(client);
        var content = new PublishableContent("facebook", "Hello", ["media-1"], TenantId: "tenant-a", IdempotencyKey: key);

        var result = await adapter.PublishAsync(content, CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal("missing_idempotency_key", result.ErrorCode);
        Assert.False(result.Retryable);
        Assert.Empty(client.IdempotencyKeys);
    }

    [Theory]
    [InlineData("photo")]
    [InlineData("reel")]
    public async Task PublishAsync_WithoutKey_DoesNotResolveStorage(string format)
    {
        var resolver = new RecordingStorageUsageResolver(("tenant-a", new FakeFacebookStorage()));
        var client = new CapturingMetaGraphClient();
        var adapter = new MetaContentPublishingAdapter(client, storageResolver: resolver);
        var content = new PublishableContent(
            "facebook", "Hello", ["content/tenant-a/a"], TenantId: "tenant-a",
            PlatformMetadata: new Dictionary<string, string> { [PlatformMetadataKeys.Facebook.Format] = format });

        var result = await adapter.PublishAsync(content, CancellationToken.None);

        Assert.Equal("missing_idempotency_key", result.ErrorCode);
        Assert.Empty(resolver.Requests);
        Assert.Empty(client.IdempotencyKeys);
    }

    [Fact]
    public async Task PublishAsync_ForAnotherChannel_StillAnswersUnsupportedChannel()
    {
        var adapter = new MetaContentPublishingAdapter(new CapturingMetaGraphClient());

        var result = await adapter.PublishAsync(new PublishableContent("x", "Hello", []), CancellationToken.None);

        Assert.Equal("unsupported_channel", result.ErrorCode);
    }

    [Fact]
    public async Task PublishAsync_WithExplicitIdempotencyKey_PassesItThroughUnchanged()
    {
        var client = new CapturingMetaGraphClient();
        var adapter = new MetaContentPublishingAdapter(client);
        var content = new PublishableContent("facebook", "Hello", [], IdempotencyKey: "outbox-key-1");

        await adapter.PublishAsync(content, CancellationToken.None);

        Assert.Equal("outbox-key-1", Assert.Single(client.IdempotencyKeys));
    }

    [Fact]
    public async Task PublishAsync_ForwardsTheSameKeyTwiceAndDifferentKeysForTheSameCaption()
    {
        var client = new CapturingMetaGraphClient();
        var adapter = new MetaContentPublishingAdapter(client);

        await adapter.PublishAsync(new PublishableContent("facebook", "Same", [], IdempotencyKey: "k-1"), CancellationToken.None);
        await adapter.PublishAsync(new PublishableContent("facebook", "Same", [], IdempotencyKey: "k-1"), CancellationToken.None);
        await adapter.PublishAsync(new PublishableContent("facebook", "Same", [], IdempotencyKey: "k-2"), CancellationToken.None);

        Assert.Equal(["k-1", "k-1", "k-2"], client.IdempotencyKeys);
    }
}
