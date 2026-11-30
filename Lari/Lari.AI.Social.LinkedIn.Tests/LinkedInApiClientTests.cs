using System.Net;
using Lari.AI.Social.Domain;
using Lari.AI.Social.LinkedIn.Configuration;
using Lari.AI.Social.LinkedIn.Infrastructure;
using Lari.AI.Social.Ports;
using Microsoft.Extensions.Options;
using Xunit;

namespace Lari.AI.Social.LinkedIn.Tests;

public sealed class LinkedInApiClientTests
{
    private sealed class Handler(HttpStatusCode status, string response) : HttpMessageHandler
    {
        public HttpRequestMessage? Request { get; private set; }
        public string? RequestBody { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Request = request;
            RequestBody = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(status) { Content = new StringContent(response) };
        }
    }

    private sealed class AccountCredentialResolver : ISocialAccountCredentialResolver
    {
        public Task<SocialAccountCredential?> ResolveAsync(
            string tenantId,
            string channel,
            string accountId,
            CancellationToken cancellationToken = default)
            => Task.FromResult<SocialAccountCredential?>(new(
                new SocialAccountReference(accountId, channel, "urn:li:organization:route", true),
                "routed-token"));
    }

    [Fact]
    public async Task PublishAsync_PostsOfficialUgcPayload()
    {
        var handler = new Handler(HttpStatusCode.Created, "{}");
        var client = new LinkedInApiClient(new HttpClient(handler) { BaseAddress = new Uri("https://api.linkedin.com") },
            Options.Create(new LinkedInOptions { AccessToken = "token", AuthorUrn = "urn:li:organization:1" }));

        var result = await client.PublishAsync(new PublishableContent("linkedin", "hello", []), "idem-1", CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Equal("/v2/ugcPosts", handler.Request!.RequestUri!.AbsolutePath);
        Assert.Equal("Bearer token", handler.Request.Headers.Authorization!.ToString());
    }

    [Fact]
    public async Task PublishAsync_NamesTheUgcMembersWithTheirDottedKeys()
    {
        var handler = new Handler(HttpStatusCode.Created, "{}");
        var client = new LinkedInApiClient(new HttpClient(handler) { BaseAddress = new Uri("https://api.linkedin.com") },
            Options.Create(new LinkedInOptions { AccessToken = "token", AuthorUrn = "urn:li:organization:1" }));

        await client.PublishAsync(new PublishableContent("linkedin", "hello", []), "idem-1", CancellationToken.None);

        using var json = System.Text.Json.JsonDocument.Parse(handler.RequestBody!);
        var root = json.RootElement;
        var share = root.GetProperty("specificContent").GetProperty("com.linkedin.ugc.ShareContent");
        Assert.Equal("hello", share.GetProperty("shareCommentary").GetProperty("text").GetString());
        Assert.Equal("NONE", share.GetProperty("shareMediaCategory").GetString());
        Assert.Equal("PUBLIC", root.GetProperty("visibility").GetProperty("com.linkedin.ugc.MemberNetworkVisibility").GetString());
        Assert.False(root.GetProperty("specificContent").TryGetProperty("comLinkedinUgcShareContent", out _));
    }

    [Fact]
    public async Task PublishAsync_RejectsStorageKeysUntilMediaBridgeExists()
    {
        var handler = new Handler(HttpStatusCode.OK, "{}");
        var client = new LinkedInApiClient(new HttpClient(handler) { BaseAddress = new Uri("https://api.linkedin.com") },
            Options.Create(new LinkedInOptions { AccessToken = "token", AuthorUrn = "urn:li:organization:1" }));

        var result = await client.PublishAsync(new PublishableContent("linkedin", "hello", ["content/a"]), "idem-1", CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal("media_not_supported", result.ErrorCode);
        Assert.Null(handler.Request);
    }

    [Fact]
    public async Task PublishAsync_WithSelectedAccount_UsesTenantCredentialAndAuthorUrn()
    {
        var handler = new Handler(HttpStatusCode.Created, "{}");
        var client = new LinkedInApiClient(
            new HttpClient(handler) { BaseAddress = new Uri("https://api.linkedin.com") },
            Options.Create(new LinkedInOptions { AccessToken = "host-token", AuthorUrn = "urn:li:organization:host" }),
            new AccountCredentialResolver());
        var content = new PublishableContent(
            "linkedin",
            "hello",
            [],
            PlatformMetadata: new Dictionary<string, string>
            {
                ["channelAccountId"] = "account-a",
                ["externalAccountId"] = "urn:li:organization:route"
            },
            TenantId: "tenant-a");

        var result = await client.PublishAsync(content, "idem-1", CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Equal("Bearer routed-token", handler.Request!.Headers.Authorization!.ToString());
        Assert.Contains("urn:li:organization:route", handler.RequestBody);
        Assert.DoesNotContain("urn:li:organization:host", handler.RequestBody);
    }
}
