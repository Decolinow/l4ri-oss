using System.Net;
using System.Text;
using Lari.AI.Social.Application;
using Lari.AI.Social.Domain;
using Lari.AI.Social.Meta.Configuration;
using Lari.AI.Social.Meta.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace Lari.AI.Social.Meta.Tests.Infrastructure;

/// <summary>Per-call deadlines, bounded responses, numeric ids, redaction and unknown-outcome publishes for Instagram.</summary>
public sealed class InstagramHardeningTests
{
    private const string IgUserId = "17841400000000001";
    private const string Token = "ig-secret-token-value";
    private const string ContainerId = "18000000000000001";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class DelegateHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        public readonly List<string> Paths = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            lock (Paths)
            {
                Paths.Add($"{request.Method} {request.RequestUri!.PathAndQuery}");
            }

            return send(request, cancellationToken);
        }

        public int Count(string prefix)
        {
            lock (Paths)
            {
                return Paths.Count(path => path.StartsWith(prefix, StringComparison.Ordinal));
            }
        }
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string body)
        => new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static async Task<HttpResponseMessage> Hang(CancellationToken ct)
    {
        await Task.Delay(Timeout.Infinite, ct);
        return new HttpResponseMessage(HttpStatusCode.OK);
    }

    private static InstagramOptions Options(string igUserId = IgUserId) => new()
    {
        AccessToken = Token,
        IgUserId = igUserId,
        ContainerPollIntervalSeconds = 0,
        ContainerPollAttempts = 2,
        RequestTimeoutSeconds = 1,
    };

    private static InstagramGraphApiClient CreateClient(
        HttpMessageHandler handler, InstagramOptions? options = null,
        Ports.IInstagramContainerStore? store = null)
        => new(
            new HttpClient(handler) { BaseAddress = new Uri("https://graph.facebook.com") },
            Microsoft.Extensions.Options.Options.Create(options ?? Options()),
            containerStore: store);


    private static PublishableContent Content() => new("instagram", "Hello", ["content/a"], TenantId: "tenant-a");

    private static Task<PublishResult> Publish(InstagramGraphApiClient client)
        => client.PublishAsync(Content(), "https://cdn.example/a.jpg", isVideo: false, "idem-1", Ct);

    private static DelegateHandler Flow(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> publish)
        => new(async (request, ct) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/media", StringComparison.Ordinal))
            {
                return Json(HttpStatusCode.OK, $$"""{"id":"{{ContainerId}}"}""");
            }

            if (request.Method == HttpMethod.Get)
            {
                return Json(HttpStatusCode.OK, """{"status_code":"FINISHED"}""");
            }

            return await publish(request, ct);
        });

    [Fact]
    public async Task MediaPublish_ThatTimesOut_IsOutcomeUnknownAndNotRetryable()
    {
        var handler = Flow((_, ct) => Hang(ct));
        var store = new InMemoryInstagramContainerStore();
        var client = CreateClient(handler, store: store);

        var result = await Publish(client);

        Assert.False(result.IsSuccess);
        Assert.Equal(InstagramErrorCodes.OutcomeUnknown, result.ErrorCode);
        Assert.False(result.Retryable);
        Assert.Contains("may or may not", result.ErrorDescription);
        Assert.Equal(ContainerId, await store.GetAsync("tenant-a", "idem-1", Ct));
    }

    [Fact]
    public async Task MediaPublish_WithAnAmbiguousTransportFailure_IsOutcomeUnknown()
    {
        var handler = Flow((_, _) => throw new HttpRequestException("connection reset by peer"));
        var client = CreateClient(handler);

        var result = await Publish(client);

        Assert.Equal(InstagramErrorCodes.OutcomeUnknown, result.ErrorCode);
        Assert.False(result.Retryable);
    }

    [Fact]
    public async Task MediaPublish_WhoseConnectionCouldNotBeOpened_IsAPlainTransportError()
    {
        var handler = Flow((_, _) => throw new HttpRequestException(HttpRequestError.ConnectionError, "refused"));
        var client = CreateClient(handler);

        var result = await Publish(client);

        Assert.Equal("transport_error", result.ErrorCode);
    }

    [Fact]
    public async Task ContainerCreate_ThatTimesOut_IsRetryableBecauseNothingWasPublished()
    {
        var handler = new DelegateHandler((_, ct) => Hang(ct));
        var client = CreateClient(handler);

        var result = await Publish(client);

        Assert.Equal("request_timeout", result.ErrorCode);
        Assert.True(result.Retryable);
        Assert.Equal(1, handler.Count("POST"));
    }

    [Fact]
    public async Task ContainerStatusPoll_ThatTimesOut_IsRetryableAndDoesNotPublish()
    {
        var handler = new DelegateHandler((request, ct) =>
            request.Method == HttpMethod.Post
                ? Task.FromResult(Json(HttpStatusCode.OK, $$"""{"id":"{{ContainerId}}"}"""))
                : Hang(ct));
        var client = CreateClient(handler);

        var result = await Publish(client);

        Assert.Equal("request_timeout", result.ErrorCode);
        Assert.True(result.Retryable);
        Assert.Equal(0, handler.Count("POST /v19.0/" + IgUserId + "/media_publish"));
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable, true)]
    [InlineData(HttpStatusCode.TooManyRequests, true)]
    [InlineData(HttpStatusCode.BadRequest, false)]
    public async Task ContainerStatusPoll_FailureRetryabilityFollowsTheStatus(HttpStatusCode status, bool retryable)
    {
        var handler = new DelegateHandler((request, _) => Task.FromResult(request.Method == HttpMethod.Post
            ? Json(HttpStatusCode.OK, $$"""{"id":"{{ContainerId}}"}""")
            : Json(status, "{}")));
        var client = CreateClient(handler);

        var result = await Publish(client);

        Assert.Equal(PublishFailures.KindForStatus((int)status), result.ErrorCode);
        Assert.Equal((int)status, result.HttpStatus);
        Assert.Equal(retryable, result.Retryable);
    }

    [Fact]
    public async Task ContainerAlreadyPublished_IsRefusedWithoutPublishingAgain()
    {
        var handler = new DelegateHandler((request, _) => Task.FromResult(request.Method == HttpMethod.Post
            ? Json(HttpStatusCode.OK, $$"""{"id":"{{ContainerId}}"}""")
            : Json(HttpStatusCode.OK, """{"status_code":"PUBLISHED"}""")));
        var client = CreateClient(handler);

        var result = await Publish(client);

        Assert.Equal(InstagramErrorCodes.ContainerAlreadyPublished, result.ErrorCode);
        Assert.False(result.Retryable);
        Assert.Equal(0, handler.Count("POST /v19.0/" + IgUserId + "/media_publish"));
    }

    [Fact]
    public async Task RememberedContainer_ThatIsNotNumeric_IsDiscardedAndNeverPlacedInAPath()
    {
        var store = new InMemoryInstagramContainerStore();
        await store.SetAsync("tenant-a", "idem-1", "../../me/accounts", DateTimeOffset.UtcNow.AddHours(1), Ct);
        var handler = Flow((_, _) => Task.FromResult(Json(HttpStatusCode.OK, """{"id":"18100000000000009"}""")));
        var client = CreateClient(handler, store: store);

        var result = await Publish(client);

        Assert.True(result.IsSuccess);
        Assert.DoesNotContain(handler.Paths, path => path.Contains("me/accounts", StringComparison.Ordinal));
        Assert.Single(handler.Paths, path => path == "POST /v19.0/" + IgUserId + "/media");
    }

    [Theory]
    [InlineData("me")]
    [InlineData("123/../456")]
    [InlineData("123?x=1")]
    [InlineData("")]
    public async Task AccountId_ThatIsNotNumeric_IsRejectedBeforeAnyCall(string igUserId)
    {
        var handler = new DelegateHandler((_, _) => Task.FromResult(Json(HttpStatusCode.OK, "{}")));
        var client = CreateClient(handler, Options(igUserId));

        var result = await Publish(client);

        Assert.False(result.IsSuccess);
        Assert.Empty(handler.Paths);
    }

    [Fact]
    public async Task ContainerId_ReturnedByInstagram_MustBeNumeric()
    {
        var handler = new DelegateHandler((_, _) => Task.FromResult(Json(HttpStatusCode.OK, """{"id":"../x"}""")));
        var client = CreateClient(handler);

        var result = await Publish(client);

        Assert.Equal("invalid_create_response", result.ErrorCode);
        Assert.Single(handler.Paths);
    }

    [Fact]
    public async Task FailureText_RedactsTheTokenInHttpErrorsAndTransportErrorsBeforeTruncation()
    {
        var padded = new string('x', 990) + Token + " access_token=" + Token;
        var http = new DelegateHandler((_, _) => Task.FromResult(Json(HttpStatusCode.BadRequest, padded)));
        var httpResult = await Publish(CreateClient(http));
        Assert.DoesNotContain(Token, httpResult.ErrorDescription);
        Assert.True(httpResult.ErrorDescription!.Length <= 1_000);

        var transport = new DelegateHandler((_, _) => throw new HttpRequestException($"failed for access_token={Token} {Token}"));
        var transportResult = await Publish(CreateClient(transport));
        Assert.Equal("transport_error", transportResult.ErrorCode);
        Assert.DoesNotContain(Token, transportResult.ErrorDescription);
    }

    [Fact]
    public async Task OversizedResponse_IsRejectedWithoutBeingBuffered()
    {
        var handler = new DelegateHandler((_, _) => Task.FromResult(Json(HttpStatusCode.OK, new string('x', GraphHttp.MaxResponseBytes + 1))));
        var client = CreateClient(handler);

        var result = await Publish(client);

        Assert.Equal("transport_error", result.ErrorCode);
        Assert.Contains("size limit", result.ErrorDescription);
    }

    [Fact]
    public void PrimaryHandler_NeverFollowsRedirects()
    {
        // The factory used by the DI registration must never follow a redirect with the token in the request.
        using var handler = (SocketsHttpHandler)MetaHttpHandler.Create();
        Assert.False(handler.AllowAutoRedirect);
    }

    [Fact]
    public async Task StatusAdapter_RejectsANonNumericMediaIdAndMapsTimeoutAndTransportFailures()
    {
        var options = Microsoft.Extensions.Options.Options.Create(Options());
        var untouched = new DelegateHandler((_, _) => Task.FromResult(Json(HttpStatusCode.OK, "{}")));
        var adapter = new InstagramPublishingStatusAdapter(new HttpClient(untouched) { BaseAddress = new Uri("https://graph.facebook.com") }, options);
        var invalid = await adapter.GetStatusAsync(new("instagram", "../me"), Ct);
        Assert.Equal(InstagramErrorCodes.InvalidMediaId, invalid.ErrorCode);
        Assert.Empty(untouched.Paths);

        var hanging = new InstagramPublishingStatusAdapter(
            new HttpClient(new DelegateHandler((_, ct) => Hang(ct))) { BaseAddress = new Uri("https://graph.facebook.com") }, options);
        var timeout = await hanging.GetStatusAsync(new("instagram", ContainerId), Ct);
        Assert.Equal("request_timeout", timeout.ErrorCode);

        var failing = new InstagramPublishingStatusAdapter(
            new HttpClient(new DelegateHandler((_, _) => throw new HttpRequestException($"boom {Token}"))) { BaseAddress = new Uri("https://graph.facebook.com") },
            options);
        var transport = await failing.GetStatusAsync(new("instagram", ContainerId), Ct);
        Assert.Equal("transport_error", transport.ErrorCode);
        Assert.DoesNotContain(Token, transport.ErrorDescription);
    }

    [Theory]
    [InlineData("v19.0/../x")]
    [InlineData("19")]
    [InlineData("v19.0?x=1")]
    [InlineData("")]
    public async Task InvalidApiVersion_IsRejectedBeforeAnyRequestIsSent(string apiVersion)
    {
        var options = Options();
        options.ApiVersion = apiVersion;
        var handler = new DelegateHandler((_, _) => throw new InvalidOperationException("no request may be sent"));

        var publish = await Publish(CreateClient(handler, options));
        var status = await new InstagramPublishingStatusAdapter(
            new HttpClient(handler) { BaseAddress = new Uri("https://graph.facebook.com") },
            Microsoft.Extensions.Options.Options.Create(options)).GetStatusAsync(new("instagram", ContainerId), Ct);

        Assert.Equal("invalid_api_version", publish.ErrorCode);
        Assert.False(publish.Retryable);
        Assert.Equal("invalid_api_version", status.ErrorCode);
        Assert.Empty(handler.Paths);
    }

    [Theory]
    [InlineData("19.0")]
    [InlineData("v19.0")]
    public async Task ValidApiVersion_ProducesTheVersionPathPrefix(string apiVersion)
    {
        var options = Options();
        options.ApiVersion = apiVersion;
        var handler = Flow((_, _) => Task.FromResult(Json(HttpStatusCode.OK, """{"id":"17900000000000001"}""")));

        await Publish(CreateClient(handler, options));

        Assert.All(handler.Paths, path => Assert.Contains(" /v19.0/", path));
        Assert.NotEmpty(handler.Paths);
    }
}
