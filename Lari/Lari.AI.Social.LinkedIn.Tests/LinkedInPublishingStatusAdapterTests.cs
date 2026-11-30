using Lari.AI.Social.Domain;
using Lari.AI.Social.LinkedIn.Configuration;
using Lari.AI.Social.LinkedIn.Infrastructure;
using Lari.AI.Social.Ports;
using Microsoft.Extensions.Options;
using Xunit;

namespace Lari.AI.Social.LinkedIn.Tests;

public sealed class LinkedInPublishingStatusAdapterTests
{
    private sealed class RecordingCredentialResolver : ISocialAccountCredentialResolver
    {
        public List<string> Tenants { get; } = [];

        public Task<SocialAccountCredential?> ResolveAsync(
            string tenantId, string channel, string accountId, CancellationToken cancellationToken = default)
        {
            Tenants.Add(tenantId);
            return Task.FromResult<SocialAccountCredential?>(null);
        }
    }

    [Fact]
    public async Task GetStatusAsync_IgnoresATenantIdInMetadata()
    {
        var resolver = new RecordingCredentialResolver();
        var adapter = new LinkedInPublishingStatusAdapter(new HttpClient(), Options.Create(new LinkedInOptions()), resolver);
        var request = new PublishingStatusRequest(
            "linkedin",
            "urn:li:share:1",
            new Dictionary<string, string> { ["channelAccountId"] = "acc", ["tenantId"] = "tenant-b" },
            TenantId: "tenant-a");

        await adapter.GetStatusAsync(request, TestContext.Current.CancellationToken);

        Assert.Equal(["tenant-a"], resolver.Tenants);
    }

    [Fact]
    public async Task GetStatusAsync_WithoutATenantField_DoesNotTakeTheTenantFromMetadata()
    {
        var resolver = new RecordingCredentialResolver();
        var adapter = new LinkedInPublishingStatusAdapter(new HttpClient(), Options.Create(new LinkedInOptions()), resolver);
        var request = new PublishingStatusRequest(
            "linkedin",
            "urn:li:share:1",
            new Dictionary<string, string> { ["channelAccountId"] = "acc", ["tenantId"] = "tenant-b" });

        var snapshot = await adapter.GetStatusAsync(request, TestContext.Current.CancellationToken);

        Assert.Equal("channel_account_not_authorized", snapshot.ErrorCode);
        Assert.Empty(resolver.Tenants);
    }
}
