using System.Net;
using Lari.AI.Social.Domain;
using Lari.AI.Social.Meta.Configuration;
using Lari.AI.Social.Meta.Infrastructure;
using Lari.AI.Social.Ports;
using Microsoft.Extensions.Options;
using Xunit;

namespace Lari.AI.Social.Meta.Tests;

public sealed class MetaGraphApiClientTests
{
    private sealed class FakeHttpMessageHandler(HttpStatusCode statusCode, string responseBody) : HttpMessageHandler
    {
        public HttpRequestMessage? LastRequest { get; private set; }
        public string? LastRequestBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastRequest = request;
            LastRequestBody = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(statusCode) { Content = new StringContent(responseBody) };
        }
    }

    private static MetaGraphApiClient CreateClient(HttpMessageHandler handler, MetaOptions? options = null)
    {
        var httpClient = new HttpClient(handler) { BaseAddress = new Uri("https://graph.facebook.com") };
        return new MetaGraphApiClient(httpClient, Microsoft.Extensions.Options.Options.Create(options ?? new MetaOptions
        {
            AccessToken = "token-123",
            PageId = "100000000000001"
        }));
    }

    private static PublishableContent CreateContent(IReadOnlyList<string>? mediaKeys = null) => new(
        "facebook", "New product launching today!", mediaKeys ?? []);

    private sealed class AccountCredentialResolver : ISocialAccountCredentialResolver
    {
        public Task<SocialAccountCredential?> ResolveAsync(
            string tenantId,
            string channel,
            string accountId,
            CancellationToken cancellationToken = default)
            => Task.FromResult<SocialAccountCredential?>(new(
                new SocialAccountReference(accountId, channel, "100000000000777", true),
                "routed-token"));
    }

    [Fact]
    public async Task PublishAsync_OnSuccess_PostsToPageFeedAndReturnsExternalId()
    {
        var handler = new FakeHttpMessageHandler(HttpStatusCode.OK, """{"id":"page1_post1"}""");
        var client = CreateClient(handler);

        var result = await client.PublishAsync(CreateContent(), "idem-1", CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Equal("page1_post1", result.ExternalPostId);
        Assert.NotNull(handler.LastRequest);
        Assert.Equal("/v27.0/100000000000001/feed", handler.LastRequest!.RequestUri!.AbsolutePath);
        Assert.Contains("New product launching today!", handler.LastRequestBody);
        Assert.Contains("token-123", handler.LastRequestBody);
    }

    [Fact]
    public async Task PublishAsync_WithMediaStorageKeys_ReturnsMediaNotSupportedFailure()
    {
        var handler = new FakeHttpMessageHandler(HttpStatusCode.OK, "{}");
        var client = CreateClient(handler);

        var result = await client.PublishAsync(CreateContent(["content/tenant-a/asset-1"]), "idem-1", CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal("media_not_supported", result.ErrorCode);
        Assert.Null(handler.LastRequest);
    }

    [Fact]
    public async Task PublishAsync_WithoutAccessToken_ReturnsNotConfiguredFailure()
    {
        var handler = new FakeHttpMessageHandler(HttpStatusCode.OK, "{}");
        var client = CreateClient(handler, new MetaOptions { PageId = "100000000000001" });

        var result = await client.PublishAsync(CreateContent(), "idem-1", CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal("provider_not_configured", result.ErrorCode);
    }

    [Fact]
    public async Task PublishAsync_OnGraphApiError_ReturnsFailureWithStatusCode()
    {
        var handler = new FakeHttpMessageHandler(HttpStatusCode.BadRequest, """{"error":{"message":"Invalid token"}}""");
        var client = CreateClient(handler);

        var result = await client.PublishAsync(CreateContent(), "idem-1", CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal("invalid_request", result.ErrorCode);
        Assert.Equal(400, result.HttpStatus);
        Assert.Contains("Invalid token", result.ErrorDescription);
    }

    [Fact]
    public async Task PublishAsync_WithSelectedAccount_UsesTenantCredentialAndExternalPageId()
    {
        var handler = new FakeHttpMessageHandler(HttpStatusCode.OK, """{"id":"routed-post"}""");
        var client = new MetaGraphApiClient(
            new HttpClient(handler) { BaseAddress = new Uri("https://graph.facebook.com") },
            Options.Create(new MetaOptions { AccessToken = "host-token", PageId = "999000000000001" }),
            new AccountCredentialResolver());
        var content = CreateContent() with
        {
            TenantId = "tenant-a",
            PlatformMetadata = new Dictionary<string, string>
            {
                ["channelAccountId"] = "account-a",
                ["externalAccountId"] = "100000000000777"
            }
        };

        var result = await client.PublishAsync(content, "idem-1", CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Equal("/v27.0/100000000000777/feed", handler.LastRequest!.RequestUri!.AbsolutePath);
        Assert.Contains("routed-token", handler.LastRequestBody);
        Assert.DoesNotContain("host-token", handler.LastRequestBody);
    }

    private static PublishableContent WithMetadata(params (string Key, string Value)[] entries)
        => CreateContent() with { PlatformMetadata = entries.ToDictionary(e => e.Key, e => e.Value) };

    [Theory]
    [InlineData("story")]
    [InlineData("")]
    [InlineData("  ")]
    public async Task PublishAsync_WithAnInvalidFormat_FailsBeforeAnyRequest(string format)
    {
        var handler = new FakeHttpMessageHandler(HttpStatusCode.OK, """{"id":"p"}""");
        var client = CreateClient(handler);

        var result = await client.PublishAsync(
            WithMetadata((PlatformMetadataKeys.Facebook.Format, format)), "idem-1", CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal("invalid_facebook_format", result.ErrorCode);
        Assert.False(result.Retryable);
        Assert.Null(handler.LastRequest);
    }

    [Fact]
    public async Task PublishAsync_WithKeysOfOtherChannels_IgnoresThemAndPublishes()
    {
        var handler = new FakeHttpMessageHandler(HttpStatusCode.OK, """{"id":"page1_post1"}""");
        var client = CreateClient(handler);

        var result = await client.PublishAsync(
            WithMetadata(
                ("instagram.share_to_feed", "maybe"),
                ("tiktok.privacy_level", "SELF_ONLY"),
                ("youtube.made_for_kids", "not-a-bool")),
            "idem-1",
            CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.NotNull(handler.LastRequest);
    }

    [Fact]
    public async Task PublishAsync_WithoutAnApiVersion_UsesTheDefaultVersion()
    {
        var handler = new FakeHttpMessageHandler(HttpStatusCode.OK, """{"id":"p"}""");
        var client = CreateClient(handler);

        await client.PublishAsync(CreateContent(), "idem-1", CancellationToken.None);

        Assert.Equal($"/{MetaOptions.DefaultApiVersion}/100000000000001/feed", handler.LastRequest!.RequestUri!.AbsolutePath);
        Assert.Equal("v27.0", MetaOptions.DefaultApiVersion);
    }

    [Theory]
    [InlineData("v25.0", "/v25.0/100000000000001/feed")]
    [InlineData("25.0", "/v25.0/100000000000001/feed")]
    [InlineData(" v19.0 ", "/v19.0/100000000000001/feed")]
    public async Task PublishAsync_WithAConfiguredApiVersion_UsesIt(string configured, string expectedPath)
    {
        var handler = new FakeHttpMessageHandler(HttpStatusCode.OK, """{"id":"p"}""");
        var client = CreateClient(handler, new MetaOptions { AccessToken = "token-123", PageId = "100000000000001", ApiVersion = configured });

        var result = await client.PublishAsync(CreateContent(), "idem-1", CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Equal(expectedPath, handler.LastRequest!.RequestUri!.AbsolutePath);
    }

    [Theory]
    [InlineData("latest")]
    [InlineData("v27")]
    [InlineData("v27.0/../me")]
    [InlineData("")]
    public async Task PublishAsync_WithAnInvalidApiVersion_FailsBeforeAnyRequest(string configured)
    {
        var handler = new FakeHttpMessageHandler(HttpStatusCode.OK, """{"id":"p"}""");
        var client = CreateClient(handler, new MetaOptions { AccessToken = "token-123", PageId = "100000000000001", ApiVersion = configured });

        var result = await client.PublishAsync(CreateContent(), "idem-1", CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal("invalid_api_version", result.ErrorCode);
        Assert.Null(handler.LastRequest);
    }
}
