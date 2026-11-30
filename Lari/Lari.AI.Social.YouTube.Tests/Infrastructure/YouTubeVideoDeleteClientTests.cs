using System.Net;
using System.Text;
using Lari.AI.Social.Application;
using Lari.AI.Social.Domain;
using Lari.AI.Social.Ports;
using Lari.AI.Social.YouTube.Configuration;
using Lari.AI.Social.YouTube.Infrastructure;
using Lari.AI.Social.YouTube.Ports;
using Lari.AI.Testing.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Lari.AI.Core.Shared.Http;

namespace Lari.AI.Social.YouTube.Tests.Infrastructure;

public sealed class YouTubeVideoDeleteClientTests
{
    private const string Token = "yt-delete-token-value";
    private const string VideoId = "dQw4w9WgXcQ";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class DelegateHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => send(request, cancellationToken);
    }

    private sealed class FixedResolver(SocialAccountCredential? credential) : ISocialAccountCredentialResolver
    {
        public Task<SocialAccountCredential?> ResolveAsync(
            string tenantId, string channel, string accountId, CancellationToken cancellationToken = default)
            => Task.FromResult(credential);
    }

    private static YouTubeDataApiVideoDeleteClient Create(
        HttpMessageHandler handler,
        string accessToken = Token,
        string baseAddress = "https://www.googleapis.com",
        ISocialAccountCredentialResolver? resolver = null)
        => new(
            new HttpClient(handler) { BaseAddress = new Uri(baseAddress) },
            Microsoft.Extensions.Options.Options.Create(new YouTubeOptions { AccessToken = accessToken, RequestTimeoutSeconds = 1 }),
            resolver);

    private static YouTubeDataApiVideoDeleteClient Create(
        Func<HttpRequestMessage, HttpResponseMessage> responder, out FakeHttpMessageHandler handler)
    {
        handler = new FakeHttpMessageHandler(responder);
        return Create(handler);
    }

    private static string ErrorBody(int code, string reason)
        => $$$"""{"error":{"code":{{{code}}},"message":"m","errors":[{"domain":"youtube.video","reason":"{{{reason}}}"}]}}""";

    private static Task<YouTubeVideoDeleteResult> Delete(YouTubeDataApiVideoDeleteClient client, string id = VideoId)
        => client.DeleteVideoAsync(new YouTubeVideoDeleteRequest(id), Ct);

    private static SocialAccountCredential Credential(string token)
        => new(new SocialAccountReference("acc-1", "youtube", "ext-1", true), token);

    private static YouTubeVideoDeleteRequest AccountRequest() => new(
        VideoId, "tenant-1", new Dictionary<string, string> { [PlatformMetadataKeys.AccountId] = "acc-1" });

    [Fact]
    public async Task Success204_IsDeleted_AndSendsAnAuthorizedDeleteToTheVideosEndpoint()
    {
        var client = Create(_ => HttpResponses.Status(HttpStatusCode.NoContent), out var handler);

        var result = await Delete(client);

        Assert.Equal(YouTubeVideoDeleteStatus.Deleted, result.Status);
        Assert.True(result.IsGone);
        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Delete, request.Method);
        Assert.Equal($"https://www.googleapis.com/youtube/v3/videos?id={VideoId}", request.Uri!.ToString());
        Assert.Equal($"Bearer {Token}", request.Headers["Authorization"]);
    }

    [Fact]
    public async Task NotFoundWithVideoNotFoundReason_IsAlreadyGone_NotAFailure()
    {
        var client = Create(_ => HttpResponses.Json(HttpStatusCode.NotFound, ErrorBody(404, "videoNotFound")), out _);

        var result = await Delete(client);

        Assert.Equal(YouTubeVideoDeleteStatus.AlreadyGone, result.Status);
        Assert.True(result.IsGone);
        Assert.Null(result.ErrorCode);
    }

    [Theory]
    [InlineData("")]
    [InlineData("<html>not found</html>")]
    [InlineData("""{"error":{"code":404,"errors":[{"reason":"notFound"}]}}""")]
    public async Task NotFoundWithoutTheVideoNotFoundReason_IsAFailure_SoAWrongEndpointIsNotReadAsDeleted(string body)
    {
        var client = Create(_ => HttpResponses.Json(HttpStatusCode.NotFound, body), out _);

        var result = await Delete(client);

        Assert.Equal(YouTubeVideoDeleteStatus.Failed, result.Status);
        Assert.False(result.IsGone);
        Assert.Equal("404", result.ErrorCode);
    }

    [Theory]
    [InlineData("quotaExceeded", YouTubeErrorCodes.QuotaExceeded, false)]
    [InlineData("dailyLimitExceeded", YouTubeErrorCodes.QuotaExceeded, false)]
    [InlineData("rateLimitExceeded", YouTubeErrorCodes.RateLimited, true)]
    [InlineData("userRateLimitExceeded", YouTubeErrorCodes.RateLimited, true)]
    [InlineData("insufficientPermissions", YouTubeErrorCodes.InsufficientScope, false)]
    [InlineData("forbidden", YouTubeErrorCodes.Forbidden, false)]
    [InlineData("somethingElse", YouTubeErrorCodes.Forbidden, false)]
    public async Task Forbidden_MapsTheDataApiReasonToTheErrorModel(string reason, string expectedCode, bool retryable)
    {
        var client = Create(_ => HttpResponses.Json(HttpStatusCode.Forbidden, ErrorBody(403, reason)), out _);

        var result = await Delete(client);

        Assert.Equal(YouTubeVideoDeleteStatus.Failed, result.Status);
        Assert.Equal(expectedCode, result.ErrorCode);
        Assert.Equal(retryable, result.Retryable);
    }

    [Fact]
    public async Task ScopeInsufficientDetail_IsInsufficientScope_EvenWithAGenericReason()
    {
        const string body = """{"error":{"code":403,"errors":[{"reason":"forbidden"}],"details":[{"reason":"ACCESS_TOKEN_SCOPE_INSUFFICIENT"}]}}""";
        var client = Create(_ => HttpResponses.Json(HttpStatusCode.Forbidden, body), out _);

        var result = await Delete(client);

        Assert.Equal(YouTubeErrorCodes.InsufficientScope, result.ErrorCode);
        Assert.False(result.Retryable);
    }

    [Fact]
    public async Task Unauthorized_IsNotRetryable()
    {
        var client = Create(_ => HttpResponses.Json(HttpStatusCode.Unauthorized, ErrorBody(401, "authError")), out _);

        var result = await Delete(client);

        Assert.Equal(YouTubeErrorCodes.Unauthorized, result.ErrorCode);
        Assert.False(result.Retryable);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, false)]
    [InlineData(HttpStatusCode.TooManyRequests, true)]
    [InlineData(HttpStatusCode.InternalServerError, true)]
    [InlineData(HttpStatusCode.BadGateway, true)]
    [InlineData(HttpStatusCode.ServiceUnavailable, true)]
    [InlineData(HttpStatusCode.GatewayTimeout, true)]
    [InlineData(HttpStatusCode.Found, false)]
    public async Task OtherStatuses_KeepTheStatusAsCode_AndOnlyTransientOnesAreRetryable(HttpStatusCode status, bool retryable)
    {
        var client = Create(_ => HttpResponses.Status(status), out _);

        var result = await Delete(client);

        Assert.Equal(((int)status).ToString(), result.ErrorCode);
        Assert.Equal(retryable, result.Retryable);
    }

    [Fact]
    public async Task ErrorText_NeverCarriesTheToken()
    {
        var client = Create(_ => HttpResponses.Json(HttpStatusCode.BadRequest, $"bad token {Token} Bearer {Token}"), out _);

        var result = await Delete(client);

        Assert.DoesNotContain(Token, result.ErrorDescription);
    }

    [Fact]
    public async Task NetworkFailure_IsRetryableTransportError_BecauseDeleteIsIdempotent()
    {
        var handler = new DelegateHandler((_, _) => throw new HttpRequestException($"connection reset {Token}"));

        var result = await Delete(Create(handler));

        Assert.Equal("transport_error", result.ErrorCode);
        Assert.True(result.Retryable);
        Assert.DoesNotContain(Token, result.ErrorDescription);
    }

    [Fact]
    public async Task Timeout_IsRetryable_NotOutcomeUnknown()
    {
        var handler = new DelegateHandler(async (_, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        var result = await Delete(Create(handler));

        Assert.Equal("request_timeout", result.ErrorCode);
        Assert.True(result.Retryable);
        Assert.NotEqual(YouTubeErrorCodes.OutcomeUnknown, result.ErrorCode);
    }

    [Fact]
    public async Task CallerCancellation_PropagatesAsOperationCanceled()
    {
        var handler = new DelegateHandler(async (_, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Create(handler).DeleteVideoAsync(new YouTubeVideoDeleteRequest(VideoId), cts.Token));
    }

    [Fact]
    public async Task OversizedResponse_IsATransportError_NotACrash()
    {
        var big = new string('x', OutboundHttp.MaxResponseBytes + 10);
        var client = Create(
            _ => new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent(big, Encoding.UTF8) }, out _);

        var result = await Delete(client);

        Assert.Equal("transport_error", result.ErrorCode);
    }

    [Theory]
    [InlineData("")]
    [InlineData("short")]
    [InlineData("dQw4w9WgXc/")]
    [InlineData("dQw4w9WgXcQ&part=snippet")]
    [InlineData("../../channels")]
    public async Task InvalidVideoId_FailsBeforeAnyRequest(string id)
    {
        var client = Create(_ => HttpResponses.Status(HttpStatusCode.NoContent), out var handler);

        var result = await Delete(client, id);

        Assert.Equal(YouTubeErrorCodes.InvalidVideoId, result.ErrorCode);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task MissingToken_FailsBeforeAnyRequest()
    {
        var handler = new FakeHttpMessageHandler(_ => HttpResponses.Status(HttpStatusCode.NoContent));

        var result = await Delete(Create(handler, accessToken: " "));

        Assert.Equal("provider_not_configured", result.ErrorCode);
        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData("http://www.googleapis.com")]
    [InlineData("https://user:pw@www.googleapis.com")]
    public async Task InsecureOrCredentialBearingBaseAddress_NeverReceivesTheToken(string baseAddress)
    {
        var handler = new FakeHttpMessageHandler(_ => HttpResponses.Status(HttpStatusCode.NoContent));

        var result = await Delete(Create(handler, baseAddress: baseAddress));

        Assert.Equal(YouTubeErrorCodes.InvalidConfiguration, result.ErrorCode);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task SelectedAccount_UsesTheResolvedCredential_NotTheHostToken()
    {
        var handler = new FakeHttpMessageHandler(_ => HttpResponses.Status(HttpStatusCode.NoContent));
        var client = Create(handler, resolver: new FixedResolver(Credential("account-token")));

        var result = await client.DeleteVideoAsync(AccountRequest(), Ct);

        Assert.Equal(YouTubeVideoDeleteStatus.Deleted, result.Status);
        Assert.Equal("Bearer account-token", Assert.Single(handler.Requests).Headers["Authorization"]);
    }

    [Fact]
    public async Task SelectedAccount_WithoutCredential_FailsClosedWithoutUsingTheHostToken()
    {
        var handler = new FakeHttpMessageHandler(_ => HttpResponses.Status(HttpStatusCode.NoContent));
        var client = Create(handler, resolver: new FixedResolver(null));

        var result = await client.DeleteVideoAsync(AccountRequest(), Ct);

        Assert.Equal("channel_account_not_authorized", result.ErrorCode);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public void AddYouTube_RegistersTheDeleteClient_AndKeepsTheExistingServices()
    {
        var services = new ServiceCollection();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection().Build();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddLogging();
        services.AddYouTube(configuration);
        services.AddYouTube(configuration);
        using var provider = services.BuildServiceProvider();

        Assert.IsType<YouTubeDataApiVideoDeleteClient>(provider.GetRequiredService<IYouTubeVideoDeleteClient>());
        Assert.IsType<YouTubeDataApiUploadClient>(provider.GetRequiredService<IYouTubeUploadClient>());
        Assert.Single(provider.GetServices<IContentPublishingStatusAdapter>());
    }
}
