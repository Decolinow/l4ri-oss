using System.Net;
using Lari.AI.Social.Domain;
using Lari.AI.Social.Meta.Configuration;
using Lari.AI.Social.Meta.Infrastructure;
using Lari.AI.Social.Meta.Ports;
using Lari.AI.Social.Ports;
using Lari.AI.Testing.Http;
using Microsoft.Extensions.Options;
using Xunit;

namespace Lari.AI.Social.Meta.Tests.Infrastructure;

/// <summary>Deletion of Facebook posts, scheduled posts and Reels, over a fake HTTP handler.</summary>
public sealed class FacebookPostDeleteClientTests
{
    private const string Token = "delete-token-789";
    private const string PostId = "100000000000001_222222222222222";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static (FacebookPostDeleteClient Client, FakeHttpMessageHandler Handler) Create(
        Func<HttpRequestMessage, HttpResponseMessage> responder,
        ISocialAccountCredentialResolver? resolver = null,
        string token = Token,
        int timeoutSeconds = 15)
    {
        var handler = new FakeHttpMessageHandler(responder);
        var client = new FacebookPostDeleteClient(
            new HttpClient(handler) { BaseAddress = new Uri("https://graph.facebook.com") },
            Options.Create(new MetaOptions { AccessToken = token, RequestTimeoutSeconds = timeoutSeconds }),
            resolver);
        return (client, handler);
    }

    private static HttpResponseMessage Ok(string body = """{"success":true}""") => HttpResponses.Json(HttpStatusCode.OK, body);

    private static HttpResponseMessage GraphError(int code, string message = "Failed", HttpStatusCode status = HttpStatusCode.BadRequest)
        => HttpResponses.Json(status, $$$"""{"error":{"message":"{{{message}}}","type":"OAuthException","code":{{{code}}},"fbtrace_id":"abc"}}""");

    [Fact]
    public async Task Delete_Success_SendsDeleteWithBearer()
    {
        var (client, handler) = Create(_ => Ok());

        var result = await client.DeletePostAsync(new FacebookPostDeleteRequest(PostId), Ct);

        Assert.Equal(FacebookPostDeleteStatus.Deleted, result.Status);
        Assert.True(result.IsGone);
        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Delete, request.Method);
        Assert.Equal($"/v27.0/{PostId}", request.Uri!.AbsolutePath);
        Assert.Equal("Bearer " + Token, request.Header("Authorization"));
        Assert.DoesNotContain(Token, request.Uri.ToString());
        Assert.Equal(string.Empty, request.Body);
    }

    [Fact]
    public async Task Delete_NotFound_IsAlreadyGone()
    {
        var (client, _) = Create(_ => HttpResponses.Json(HttpStatusCode.NotFound, """{"error":{"message":"gone","code":100}}"""));

        var result = await client.DeletePostAsync(new FacebookPostDeleteRequest(PostId), Ct);

        Assert.Equal(FacebookPostDeleteStatus.AlreadyGone, result.Status);
        Assert.True(result.IsGone);
    }

    [Fact]
    public async Task Delete_SuccessFalse_Fails()
    {
        var (client, _) = Create(_ => Ok("""{"success":false}"""));

        var result = await client.DeletePostAsync(new FacebookPostDeleteRequest(PostId), Ct);

        Assert.Equal(FacebookPostDeleteStatus.Failed, result.Status);
        Assert.Equal("facebook_delete_rejected", result.ErrorCode);
        Assert.False(result.Retryable);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("{}")]
    public async Task Delete_UnrecognisedSuccessBody_Fails(string body)
    {
        var (client, _) = Create(_ => Ok(body));

        var result = await client.DeletePostAsync(new FacebookPostDeleteRequest(PostId), Ct);

        Assert.Equal("invalid_delete_response", result.ErrorCode);
        Assert.False(result.IsGone);
    }

    [Theory]
    [InlineData("")]
    [InlineData("12/../34")]
    [InlineData("1?fields=id")]
    [InlineData("abc_123")]
    [InlineData("1 2")]
    public async Task Delete_InvalidId_SendsNothing(string id)
    {
        var (client, handler) = Create(_ => Ok());

        var result = await client.DeletePostAsync(new FacebookPostDeleteRequest(id), Ct);

        Assert.Equal("invalid_post_id", result.ErrorCode);
        Assert.False(result.Retryable);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Delete_IdAboveSixtyFourCharacters_SendsNothing()
    {
        var (client, handler) = Create(_ => Ok());

        var result = await client.DeletePostAsync(new FacebookPostDeleteRequest(new string('1', 65)), Ct);

        Assert.Equal("invalid_post_id", result.ErrorCode);
        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData(190, "facebook_token_invalid", false)]
    [InlineData(10, "facebook_permission_missing", false)]
    [InlineData(200, "facebook_permission_missing", false)]
    [InlineData(4, "facebook_rate_limited", true)]
    [InlineData(613, "facebook_rate_limited", true)]
    [InlineData(100, "facebook_invalid_parameter", false)]
    public async Task Delete_GraphErrors_MapToStableCodes(int graphCode, string expected, bool retryable)
    {
        var (client, _) = Create(_ => GraphError(graphCode, $"Echo {Token}"));

        var result = await client.DeletePostAsync(new FacebookPostDeleteRequest(PostId), Ct);

        Assert.Equal(FacebookPostDeleteStatus.Failed, result.Status);
        Assert.Equal(expected, result.ErrorCode);
        Assert.Equal(retryable, result.Retryable);
        Assert.DoesNotContain(Token, result.ErrorDescription);
    }

    [Fact]
    public async Task Delete_UnknownGraphError_KeepsTheHttpStatus_AndIsNotRetryable()
    {
        var (client, _) = Create(_ => GraphError(99999, "Odd", HttpStatusCode.InternalServerError));

        var result = await client.DeletePostAsync(new FacebookPostDeleteRequest(PostId), Ct);

        Assert.Equal("500", result.ErrorCode);
        Assert.False(result.Retryable);
    }

    [Fact]
    public async Task Delete_Timeout_IsRetryable()
    {
        var (client, _) = Create(
            _ => throw new TaskCanceledException("slow"), timeoutSeconds: 1);

        // The handler throws a cancellation that is not the caller's: the client reports a timeout.
        var result = await client.DeletePostAsync(new FacebookPostDeleteRequest(PostId), Ct);

        Assert.Equal("request_timeout", result.ErrorCode);
        Assert.True(result.Retryable);
    }

    [Fact]
    public async Task Delete_TransportFailure_IsRetryable_AndRedacted()
    {
        var (client, _) = Create(_ => throw new HttpRequestException($"reset while sending {Token}"));

        var result = await client.DeletePostAsync(new FacebookPostDeleteRequest(PostId), Ct);

        Assert.Equal("transport_error", result.ErrorCode);
        Assert.True(result.Retryable);
        Assert.DoesNotContain(Token, result.ErrorDescription);
    }

    [Fact]
    public async Task Delete_CallerCancellation_SurfacesAsOperationCanceled()
    {
        using var cancellation = new CancellationTokenSource();
        var (client, _) = Create(_ =>
        {
            cancellation.Cancel();
            throw new OperationCanceledException(cancellation.Token);
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => client.DeletePostAsync(new FacebookPostDeleteRequest(PostId), cancellation.Token));
    }

    [Fact]
    public async Task Delete_UsesSelectedAccountToken()
    {
        var resolver = new FakeResolver("routed-token");
        var (client, handler) = Create(_ => Ok(), resolver);

        var result = await client.DeletePostAsync(
            new FacebookPostDeleteRequest(
                PostId, "tenant-a", new Dictionary<string, string> { ["socialAccountId"] = "acc-1" }),
            Ct);

        Assert.Equal(FacebookPostDeleteStatus.Deleted, result.Status);
        Assert.Equal("Bearer routed-token", Assert.Single(handler.Requests).Header("Authorization"));
        Assert.Equal(("tenant-a", "facebook", "acc-1"), resolver.Seen);
    }

    [Fact]
    public async Task Delete_MissingOrInactiveAccount_FailsWithoutARequest()
    {
        var (withoutResolver, handlerA) = Create(_ => Ok());
        var (withInactive, handlerB) = Create(_ => Ok(), new FakeResolver(null));
        var request = new FacebookPostDeleteRequest(
            PostId, "tenant-a", new Dictionary<string, string> { ["socialAccountId"] = "acc-1" });

        var a = await withoutResolver.DeletePostAsync(request, Ct);
        var b = await withInactive.DeletePostAsync(request, Ct);

        Assert.Equal("channel_account_not_authorized", a.ErrorCode);
        Assert.Equal("channel_account_not_authorized", b.ErrorCode);
        Assert.Empty(handlerA.Requests);
        Assert.Empty(handlerB.Requests);
    }

    [Fact]
    public async Task Delete_WithoutAToken_IsProviderNotConfigured()
    {
        var (client, handler) = Create(_ => Ok(), token: "");

        var result = await client.DeletePostAsync(new FacebookPostDeleteRequest(PostId), Ct);

        Assert.Equal("provider_not_configured", result.ErrorCode);
        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData("100000000000001_222222222222222")] // a feed or photo post
    [InlineData("222222222222222")] // a scheduled or unpublished post or a Reel video_id
    public async Task Delete_EveryKindOfObject_UsesTheSameRoute(string id)
    {
        var (client, handler) = Create(_ => Ok());

        await client.DeletePostAsync(new FacebookPostDeleteRequest(id), Ct);

        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Delete, request.Method);
        Assert.Equal($"/v27.0/{id}", request.Uri!.AbsolutePath);
        Assert.Equal(string.Empty, request.Uri.Query);
    }

    private sealed class FakeResolver(string? token) : ISocialAccountCredentialResolver
    {
        public (string Tenant, string Network, string Account)? Seen { get; private set; }

        public Task<SocialAccountCredential?> ResolveAsync(
            string tenantId, string network, string accountId, CancellationToken cancellationToken = default)
        {
            Seen = (tenantId, network, accountId);
            return Task.FromResult(token is null
                ? null
                : new SocialAccountCredential(new SocialAccountReference(accountId, network, "100000000000001", true), token));
        }
    }
}
