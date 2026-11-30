using Lari.AI.Social.Application;
using Lari.AI.Social.Domain;
using Lari.AI.Social.Ports;
using Xunit;

namespace Lari.AI.Social.Tests.Application;

public sealed class CompositeContentPublisherTests
{
    private class FakeAdapter(string network, PublishResult result) : IContentPublishingAdapter
    {
        public IReadOnlySet<string> SupportedNetworks { get; } = new HashSet<string> { network };
        public virtual bool SupportsAccountRouting => false;
        public PublishableContent? LastPublished { get; private set; }

        public Task<PublishResult> PublishAsync(PublishableContent content, CancellationToken cancellationToken)
        {
            LastPublished = content;
            return Task.FromResult(result);
        }
    }

    private sealed class RoutedFakeAdapter(string network) : FakeAdapter(network, PublishResult.Success("routed-1"))
    {
        public override bool SupportsAccountRouting => true;
    }

    private static PublishableContent CreateContent(string network) => new(
        Network: network,
        Caption: "New product drop",
        MediaStorageKeys: ["content/tenant-1/asset-1"]);

    [Fact]
    public async Task PublishAsync_RoutesToAdapterSupportingTheNetwork()
    {
        var instagram = new FakeAdapter("instagram", PublishResult.Success("ig-1"));
        var linkedin = new FakeAdapter("linkedin", PublishResult.Success("li-1"));
        var publisher = new CompositeContentPublisher([instagram, linkedin]);

        var result = await publisher.PublishAsync(CreateContent("linkedin"), CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Equal("li-1", result.ExternalPostId);
        Assert.Null(instagram.LastPublished);
        Assert.NotNull(linkedin.LastPublished);
    }

    [Theory]
    [InlineData("socialAccountId")]
    [InlineData("channelAccountId")]
    public async Task PublishAsync_ABlankAccountKey_IsRefusedInsteadOfUsingTheHostCredential(string key)
    {
        var routed = new RoutedFakeAdapter("instagram");
        var plain = new FakeAdapter("linkedin", PublishResult.Success("li-1"));
        var publisher = new CompositeContentPublisher([routed, plain]);

        foreach (var network in new[] { "instagram", "linkedin" })
        {
            var content = CreateContent(network) with { PlatformMetadata = new Dictionary<string, string> { [key] = "  " } };

            var result = await publisher.PublishAsync(content, CancellationToken.None);

            Assert.False(result.IsSuccess);
            Assert.Equal("network_account_selection_invalid", result.ErrorCode);
        }

        Assert.Null(routed.LastPublished);
        Assert.Null(plain.LastPublished);
    }

    [Fact]
    public async Task PublishAsync_MatchesNetworkCaseInsensitively()
    {
        var instagram = new FakeAdapter("instagram", PublishResult.Success("ig-1"));
        var publisher = new CompositeContentPublisher([instagram]);

        var result = await publisher.PublishAsync(CreateContent("INSTAGRAM"), CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.NotNull(instagram.LastPublished);
    }

    [Fact]
    public async Task PublishAsync_WhenNoAdapterConfigured_ReturnsFailure()
    {
        var publisher = new CompositeContentPublisher([]);

        var result = await publisher.PublishAsync(CreateContent("tiktok"), CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal("network_not_configured", result.ErrorCode);
    }

    [Fact]
    public async Task PublishAsync_WithSelectedAccount_RefusesHostCredentialFallback()
    {
        var adapter = new FakeAdapter("instagram", PublishResult.Success("ig-1"));
        var publisher = new CompositeContentPublisher([adapter]);
        var content = CreateContent("instagram") with
        {
            PlatformMetadata = new Dictionary<string, string> { ["socialAccountId"] = "social-1" }
        };

        var result = await publisher.PublishAsync(content, CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal("network_account_routing_not_supported", result.ErrorCode);
        Assert.Null(adapter.LastPublished);
    }

    [Theory]
    [InlineData("socialAccountId")]
    [InlineData("channelAccountId")]
    public async Task PublishAsync_WithEitherAccountKey_RefusesHostCredentialFallback(string key)
    {
        var adapter = new FakeAdapter("instagram", PublishResult.Success("ig-1"));
        var publisher = new CompositeContentPublisher([adapter]);
        var content = CreateContent("instagram") with
        {
            PlatformMetadata = new Dictionary<string, string> { [key] = "social-1" }
        };

        var result = await publisher.PublishAsync(content, CancellationToken.None);

        Assert.Equal("network_account_routing_not_supported", result.ErrorCode);
        Assert.Null(adapter.LastPublished);
    }

    [Theory]
    [InlineData("socialAccountId")]
    [InlineData("channelAccountId")]
    public async Task PublishAsync_WithEitherAccountKey_AllowsAdapterThatRoutesAccounts(string key)
    {
        var adapter = new RoutedFakeAdapter("youtube");
        var publisher = new CompositeContentPublisher([adapter]);
        var content = CreateContent("youtube") with
        {
            PlatformMetadata = new Dictionary<string, string> { [key] = "social-1" }
        };

        var result = await publisher.PublishAsync(content, CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.NotNull(adapter.LastPublished);
    }

    [Fact]
    public async Task PublishAsync_WithSelectedAccount_AllowsAdapterThatExplicitlyRoutesAccounts()
    {
        var adapter = new RoutedFakeAdapter("youtube");
        var publisher = new CompositeContentPublisher([adapter]);
        var content = CreateContent("youtube") with
        {
            PlatformMetadata = new Dictionary<string, string> { ["socialAccountId"] = "social-1" }
        };

        var result = await publisher.PublishAsync(content, CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.NotNull(adapter.LastPublished);
    }
}
