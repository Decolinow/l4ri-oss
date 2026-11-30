using Lari.AI.Social.Domain;
using Lari.AI.Social.Ports;
using Lari.AI.Social.LinkedIn.Application;
using Lari.AI.Social.LinkedIn.Ports;
using Xunit;

namespace Lari.AI.Social.LinkedIn.Tests;

public sealed class LinkedInContentPublishingAdapterTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task PublishAsync_WithoutIdempotencyKey_FailsWithMissingIdempotencyKeyAndSendsNothing(string? key)
    {
        var client = new RecordingClient();
        var adapter = new LinkedInContentPublishingAdapter(client);

        var result = await adapter.PublishAsync(Content("launch day", key), CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal("missing_idempotency_key", result.ErrorCode);
        Assert.False(result.Retryable);
        Assert.Empty(client.Keys);
    }

    [Fact]
    public async Task PublishAsync_ForAnotherChannel_StillAnswersUnsupportedChannel()
    {
        var adapter = new LinkedInContentPublishingAdapter(new RecordingClient());

        var result = await adapter.PublishAsync(new PublishableContent("x", "hi", []), CancellationToken.None);

        Assert.Equal("unsupported_channel", result.ErrorCode);
    }

    [Fact]
    public async Task SuppliedIdempotencyKeyIsForwardedUnchanged()
    {
        var client = new RecordingClient();
        var adapter = new LinkedInContentPublishingAdapter(client);

        await adapter.PublishAsync(Content("launch day", idempotencyKey: "campaign-7"), CancellationToken.None);

        Assert.Equal("campaign-7", Assert.Single(client.Keys));
    }

    [Fact]
    public async Task SameKeyIsForwardedTwiceAndDifferentKeysForTheSameCaptionStayDifferent()
    {
        var client = new RecordingClient();
        var adapter = new LinkedInContentPublishingAdapter(client);

        await adapter.PublishAsync(Content("same", "k-1"), CancellationToken.None);
        await adapter.PublishAsync(Content("same", "k-1"), CancellationToken.None);
        await adapter.PublishAsync(Content("same", "k-2"), CancellationToken.None);

        Assert.Equal(["k-1", "k-1", "k-2"], client.Keys);
    }

    private static PublishableContent Content(string caption, string? idempotencyKey = null)
        => new("linkedin", caption, [], IdempotencyKey: idempotencyKey);

    private sealed class RecordingClient : ILinkedInClient
    {
        public List<string> Keys { get; } = [];

        public Task<PublishResult> PublishAsync(PublishableContent content, string idempotencyKey, CancellationToken cancellationToken)
        {
            Keys.Add(idempotencyKey);
            return Task.FromResult(PublishResult.Success("li-1"));
        }
    }
}
