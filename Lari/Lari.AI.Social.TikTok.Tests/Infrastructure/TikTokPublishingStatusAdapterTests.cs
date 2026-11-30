using System.Net;
using Lari.AI.Social.Domain;
using Lari.AI.Social.Ports;
using Lari.AI.Social.TikTok.Configuration;
using Lari.AI.Social.TikTok.Infrastructure;
using Microsoft.Extensions.Options;
using Xunit;

namespace Lari.AI.Social.TikTok.Tests.Infrastructure;

public sealed class TikTokPublishingStatusAdapterTests
{
    private sealed class RecordingCredentialResolver(string authorizedTenant) : ISocialAccountCredentialResolver
    {
        public List<string> Tenants { get; } = [];

        public Task<SocialAccountCredential?> ResolveAsync(
            string tenantId, string channel, string accountId, CancellationToken cancellationToken = default)
        {
            Tenants.Add(tenantId);
            SocialAccountCredential? credential = tenantId == authorizedTenant
                ? new SocialAccountCredential(new SocialAccountReference(accountId, channel, "external-1", true), "token-from-account")
                : null;
            return Task.FromResult(credential);
        }
    }

    private sealed class StatusHandler : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"data":{"status":"PUBLISH_COMPLETE"}}""")
            });
        }
    }

    private static TikTokPublishingStatusAdapter CreateAdapter(StatusHandler handler, ISocialAccountCredentialResolver resolver)
        => new(
            new HttpClient(handler) { BaseAddress = new Uri("https://open.tiktokapis.com") },
            Options.Create(new TikTokOptions()),
            resolver);

    private sealed class AccountRecordingResolver : ISocialAccountCredentialResolver
    {
        public List<string> AccountIds { get; } = [];

        public Task<SocialAccountCredential?> ResolveAsync(
            string tenantId, string network, string accountId, CancellationToken cancellationToken = default)
        {
            AccountIds.Add(accountId);
            return Task.FromResult<SocialAccountCredential?>(new SocialAccountCredential(
                new SocialAccountReference(accountId, network, "external-1", true), "token-from-account"));
        }
    }

    [Theory]
    [InlineData("socialAccountId", "new-acc")]
    [InlineData("channelAccountId", "old-acc")]
    public async Task GetStatusAsync_SelectsTheAccountFromEitherKey(string key, string value)
    {
        var resolver = new AccountRecordingResolver();
        var adapter = CreateAdapter(new StatusHandler(), resolver);

        await adapter.GetStatusAsync(
            new PublishingStatusRequest(
                "tiktok", "pub-1", new Dictionary<string, string> { [key] = value }, TenantId: "tenant-a"),
            TestContext.Current.CancellationToken);

        Assert.Equal([value], resolver.AccountIds);
    }

    [Fact]
    public async Task GetStatusAsync_PrefersSocialAccountIdWhenBothKeysCarryDifferentAccounts()
    {
        var resolver = new AccountRecordingResolver();
        var adapter = CreateAdapter(new StatusHandler(), resolver);

        await adapter.GetStatusAsync(
            new PublishingStatusRequest(
                "tiktok",
                "pub-1",
                new Dictionary<string, string> { ["channelAccountId"] = "old-acc", ["socialAccountId"] = "new-acc" },
                TenantId: "tenant-a"),
            TestContext.Current.CancellationToken);

        Assert.Equal(["new-acc"], resolver.AccountIds);
    }

    [Fact]
    public async Task GetStatusAsync_IgnoresATenantIdInMetadata()
    {
        var resolver = new RecordingCredentialResolver("tenant-a");
        var adapter = CreateAdapter(new StatusHandler(), resolver);
        var request = new PublishingStatusRequest(
            "tiktok",
            "pub-1",
            new Dictionary<string, string> { ["channelAccountId"] = "acc", ["tenantId"] = "tenant-b" },
            TenantId: "tenant-a");

        var snapshot = await adapter.GetStatusAsync(request, TestContext.Current.CancellationToken);

        Assert.Equal(["tenant-a"], resolver.Tenants);
        Assert.Equal(PublishingRemoteStatus.Published, snapshot.Status);
    }

    [Fact]
    public async Task GetStatusAsync_WithoutATenantField_DoesNotTakeTheTenantFromMetadata()
    {
        var resolver = new RecordingCredentialResolver("tenant-b");
        var handler = new StatusHandler();
        var adapter = CreateAdapter(handler, resolver);
        var request = new PublishingStatusRequest(
            "tiktok",
            "pub-1",
            new Dictionary<string, string> { ["channelAccountId"] = "acc", ["tenantId"] = "tenant-b" });

        var snapshot = await adapter.GetStatusAsync(request, TestContext.Current.CancellationToken);

        Assert.Equal("channel_account_not_authorized", snapshot.ErrorCode);
        Assert.Empty(resolver.Tenants);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task GetStatusAsync_NeverReturnsAPermalink_BecauseTheStatusApiHasNoShareUrl()
    {
        var handler = new StatusHandler();
        var adapter = CreateAdapter(handler, new RecordingCredentialResolver("tenant-a"));

        var snapshot = await adapter.GetStatusAsync(
            new PublishingStatusRequest(
                "tiktok",
                "pub-1",
                new Dictionary<string, string> { ["channelAccountId"] = "acc" },
                TenantId: "tenant-a"),
            TestContext.Current.CancellationToken);

        Assert.Equal(PublishingRemoteStatus.Published, snapshot.Status);
        Assert.Null(snapshot.PermalinkUrl);
    }
}
