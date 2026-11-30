using Lari.AI.Social.Application;
using Lari.AI.Social.Domain;
using Lari.AI.Social.Ports;
using Xunit;

namespace Lari.AI.Social.Tests.Application;

public sealed class PublishingAccountMetadataTests
{
    private sealed class RecordingResolver : ISocialAccountCredentialResolver
    {
        public List<string> AccountIds { get; } = [];

        public Task<SocialAccountCredential?> ResolveAsync(
            string tenantId, string network, string accountId, CancellationToken cancellationToken = default)
        {
            AccountIds.Add(accountId);
            return Task.FromResult<SocialAccountCredential?>(new SocialAccountCredential(
                new SocialAccountReference(accountId, network, "external-1", true), "token"));
        }
    }

    [Theory]
    [InlineData("socialAccountId", "acc-new")]
    [InlineData("channelAccountId", "acc-old")]
    public async Task ResolveSelectedCredentialAsync_ReadsEitherKey(string key, string value)
    {
        var resolver = new RecordingResolver();

        var credential = await PublishingAccountMetadata.ResolveSelectedCredentialAsync(
            resolver, "tenant-a", "tiktok", new Dictionary<string, string> { [key] = value }, CancellationToken.None);

        Assert.NotNull(credential);
        Assert.Equal([value], resolver.AccountIds);
    }

    [Fact]
    public async Task ResolveSelectedCredentialAsync_PrefersSocialAccountIdWhenBothAreSet()
    {
        var resolver = new RecordingResolver();
        var metadata = new Dictionary<string, string>
        {
            ["channelAccountId"] = "acc-old",
            ["socialAccountId"] = "acc-new"
        };

        await PublishingAccountMetadata.ResolveSelectedCredentialAsync(
            resolver, "tenant-a", "tiktok", metadata, CancellationToken.None);

        Assert.Equal(["acc-new"], resolver.AccountIds);
    }

    [Theory]
    [InlineData("socialAccountId")]
    [InlineData("channelAccountId")]
    public void TryGetSelectedAccount_ReadsEitherKey(string key)
    {
        var content = new PublishableContent("tiktok", "caption", [], PlatformMetadata: new Dictionary<string, string> { [key] = " acc " });

        Assert.True(PublishingAccountMetadata.TryGetSelectedAccount(content, out var accountId));
        Assert.Equal("acc", accountId);
    }
}
