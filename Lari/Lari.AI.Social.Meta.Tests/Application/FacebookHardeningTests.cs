using System.Net;
using System.Text;
using Lari.AI.Social.Domain;
using Lari.AI.Social.Meta.Application;
using Lari.AI.Social.Meta.Configuration;
using Lari.AI.Social.Meta.Infrastructure;
using Lari.AI.Social.Meta.Ports;
using Xunit;

namespace Lari.AI.Social.Meta.Tests.Application;

/// <summary>Per-call deadlines, bounded responses, the page id pattern and the atomic Reel session reservation.</summary>
public sealed class FacebookHardeningTests
{
    private const string PageId = "100000000000001";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class DelegateHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        public int Calls;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            return send(request, cancellationToken);
        }
    }

    private static MetaGraphApiClient CreateClient(
        HttpMessageHandler handler, MetaOptions? options = null, IFacebookReelSessionStore? sessions = null)
        => new(
            new HttpClient(handler) { BaseAddress = new Uri("https://graph.facebook.com") },
            Microsoft.Extensions.Options.Options.Create(options ?? new MetaOptions
            {
                AccessToken = "token-123",
                PageId = PageId,
                RequestTimeoutSeconds = 1,
            }),
            reelSessions: sessions);

    private static DelegateHandler Hanging() => new(async (_, ct) =>
    {
        await Task.Delay(Timeout.Infinite, ct);
        return new HttpResponseMessage(HttpStatusCode.OK);
    });

    private static PublishableContent Feed() => new("facebook", "Hello", [], TenantId: "tenant-a");

    [Fact]
    public async Task FeedPost_ThatTimesOut_IsOutcomeUnknownAndNotRetryable()
    {
        var handler = Hanging();
        var client = CreateClient(handler);

        var result = await client.PublishAsync(Feed(), "idem-1", Ct);

        Assert.False(result.IsSuccess);
        Assert.Equal(FacebookErrorCodes.OutcomeUnknown, result.ErrorCode);
        Assert.False(result.Retryable);
        Assert.Contains("may or may not", result.ErrorDescription);
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task PhotoPost_ThatTimesOut_IsOutcomeUnknownAndNotRetryable()
    {
        var client = CreateClient(Hanging());
        var content = new PublishableContent(
            "facebook", "Hello", ["img-1"],
            PlatformMetadata: new Dictionary<string, string> { ["facebook.format"] = "photo" },
            TenantId: "tenant-a");
        var media = new FacebookMedia("img-1", "image/png", 3, "https://cdn.example.com/a.png", _ => Task.FromResult<Stream?>(null));

        var result = await client.PublishAsync(content, "idem-1", media, Ct);

        Assert.Equal(FacebookErrorCodes.OutcomeUnknown, result.ErrorCode);
        Assert.False(result.Retryable);
    }

    [Theory]
    [InlineData(HttpRequestError.ConnectionError)]
    [InlineData(HttpRequestError.NameResolutionError)]
    [InlineData(HttpRequestError.SecureConnectionError)]
    [InlineData(HttpRequestError.ProxyTunnelError)]
    public async Task FeedPost_FailingBeforeAConnectionExisted_IsAPlainTransportError(HttpRequestError error)
    {
        var handler = new DelegateHandler((_, _) => throw new HttpRequestException(error, "no connection"));
        var client = CreateClient(handler);

        var result = await client.PublishAsync(Feed(), "idem-1", Ct);

        Assert.Equal("transport_error", result.ErrorCode);
        Assert.Equal("transport_error", result.ErrorKind);

        // The request never left, so nothing was posted and a repeat is safe.
        Assert.True(result.Retryable);
    }

    [Theory]
    [InlineData(HttpRequestError.Unknown)]
    [InlineData(HttpRequestError.ExtendedConnectNotSupported)]
    [InlineData(HttpRequestError.InvalidResponse)]
    public async Task FeedPost_FailingAfterTheRequestMayHaveBeenSent_IsOutcomeUnknown(HttpRequestError error)
    {
        var handler = new DelegateHandler((_, _) => throw new HttpRequestException(error, "connection reset"));
        var client = CreateClient(handler);

        var result = await client.PublishAsync(Feed(), "idem-1", Ct);

        Assert.Equal(FacebookErrorCodes.OutcomeUnknown, result.ErrorCode);
        Assert.False(result.Retryable);
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task PhotoPost_FailingAfterTheRequestMayHaveBeenSent_IsOutcomeUnknown()
    {
        var client = CreateClient(new DelegateHandler((_, _) => throw new HttpRequestException(HttpRequestError.Unknown, "reset")));
        var content = new PublishableContent(
            "facebook", "Hello", ["img-1"],
            PlatformMetadata: new Dictionary<string, string> { ["facebook.format"] = "photo" },
            TenantId: "tenant-a");
        var media = new FacebookMedia("img-1", "image/png", 3, "https://cdn.example.com/a.png", _ => Task.FromResult<Stream?>(null));

        var result = await client.PublishAsync(content, "idem-1", media, Ct);

        Assert.Equal(FacebookErrorCodes.OutcomeUnknown, result.ErrorCode);
        Assert.False(result.Retryable);
    }

    private static DelegateHandler ReelHandler(Func<int, HttpRequestMessage, HttpResponseMessage> onPost)
    {
        var posts = 0;
        return new DelegateHandler((request, _) =>
        {
            if (request.Method == HttpMethod.Get)
            {
                return Task.FromResult(Json("""{"status":{"video_status":"upload_complete"}}"""));
            }

            if (request.RequestUri!.Host.StartsWith("rupload", StringComparison.Ordinal))
            {
                return Task.FromResult(Json("""{"success":true}"""));
            }

            return Task.FromResult(onPost(Interlocked.Increment(ref posts), request));
        });
    }

    private static FacebookMedia ReelMedia()
        => new("vid-1", "video/mp4", 3, null, _ => Task.FromResult<Stream?>(new MemoryStream([1, 2, 3])));

    [Fact]
    public async Task Reel_FinishFailingAfterTheRequestMayHaveBeenSent_IsOutcomeUnknownAndKeepsTheSession()
    {
        var store = new InMemoryFacebookReelSessionStore();
        var handler = ReelHandler((n, _) => n == 1
            ? Json("""{"video_id":"video-1","upload_url":"https://rupload.facebook.com/video-upload/v27.0/video-1"}""")
            : throw new HttpRequestException(HttpRequestError.Unknown, "reset"));
        var client = CreateClient(handler, new MetaOptions { AccessToken = "t", PageId = PageId, ReelPollIntervalSeconds = 0, RequestTimeoutSeconds = 30 }, store);

        var result = await client.PublishAsync(Reel(), "idem-1", ReelMedia(), Ct);

        Assert.Equal(FacebookErrorCodes.OutcomeUnknown, result.ErrorCode);
        Assert.False(result.Retryable);
        Assert.NotNull(await store.GetAsync("tenant-a", $"{PageId}:idem-1", Ct));
    }

    [Fact]
    public async Task Reel_FinishFailingBeforeAConnectionExisted_StaysRetryable()
    {
        var handler = ReelHandler((n, _) => n == 1
            ? Json("""{"video_id":"video-1","upload_url":"https://rupload.facebook.com/video-upload/v27.0/video-1"}""")
            : throw new HttpRequestException(HttpRequestError.ConnectionError, "refused"));
        var client = CreateClient(handler, new MetaOptions { AccessToken = "t", PageId = PageId, ReelPollIntervalSeconds = 0, RequestTimeoutSeconds = 30 }, new InMemoryFacebookReelSessionStore());

        var result = await client.PublishAsync(Reel(), "idem-1", ReelMedia(), Ct);

        Assert.Equal("transport_error", result.ErrorCode);
        Assert.True(result.Retryable);
    }

    [Fact]
    public async Task Reel_StartFailingAfterTheRequestMayHaveBeenSent_StaysRetryable()
    {
        var handler = ReelHandler((_, _) => throw new HttpRequestException(HttpRequestError.Unknown, "reset"));
        var client = CreateClient(handler, new MetaOptions { AccessToken = "t", PageId = PageId, RequestTimeoutSeconds = 30 }, new InMemoryFacebookReelSessionStore());

        var result = await client.PublishAsync(Reel(), "idem-1", ReelMedia(), Ct);

        Assert.Equal("transport_error", result.ErrorCode);
        Assert.True(result.Retryable);
    }

    [Fact]
    public async Task CallerCancellation_IsNotReportedAsATimeout()
    {
        var client = CreateClient(Hanging());
        using var cts = new CancellationTokenSource();
        cts.CancelAfter(TimeSpan.FromMilliseconds(50));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.PublishAsync(Feed(), "idem-1", cts.Token));
    }

    [Fact]
    public async Task OversizedResponse_IsRejectedWithoutBeingBuffered()
    {
        var handler = new DelegateHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new MemoryStream(Encoding.UTF8.GetBytes(new string('x', GraphHttp.MaxResponseBytes + 10))))
        }));
        var client = CreateClient(handler);

        var result = await client.PublishAsync(Feed(), "idem-1", Ct);

        Assert.False(result.IsSuccess);
        Assert.Equal(FacebookErrorCodes.OutcomeUnknown, result.ErrorCode);
        Assert.False(result.Retryable);
    }

    [Theory]
    [InlineData("../me")]
    [InlineData("123/../456")]
    [InlineData("page-1")]
    [InlineData("123?fields=x")]
    [InlineData("123\n")]
    [InlineData("")]
    public async Task InvalidPageId_FromTheHostConfiguration_FailsBeforeAnyRequest(string pageId)
    {
        var handler = new DelegateHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));
        var client = CreateClient(handler, new MetaOptions { AccessToken = "t", PageId = pageId });

        var result = await client.PublishAsync(Feed(), "idem-1", Ct);

        Assert.False(result.IsSuccess);
        Assert.Contains(result.ErrorCode, new[] { "invalid_page_id", "provider_not_configured" });
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task InvalidPageId_ForAReel_FailsBeforeAnyRequest()
    {
        var handler = new DelegateHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));
        var client = CreateClient(handler, new MetaOptions { AccessToken = "t", PageId = "12/../34" });
        var content = new PublishableContent(
            "facebook", "x", ["v"],
            PlatformMetadata: new Dictionary<string, string> { ["facebook.format"] = "reel" }, TenantId: "tenant-a");

        var result = await client.PublishAsync(content, "idem-1", Ct);

        Assert.Equal("invalid_page_id", result.ErrorCode);
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task ValidDigitsPageId_IsAccepted()
    {
        var handler = new DelegateHandler((_, _) => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"id":"1_2"}""") }));
        var client = CreateClient(handler);

        var result = await client.PublishAsync(Feed(), "idem-1", Ct);

        Assert.True(result.IsSuccess);
    }

    [Fact]
    public async Task InMemoryStore_TryReserve_GrantsTheKeyToExactlyOneCaller()
    {
        var store = new InMemoryFacebookReelSessionStore();
        var expires = DateTimeOffset.UtcNow.AddMinutes(5);

        var results = await Task.WhenAll(Enumerable.Range(0, 64).Select(_ => Task.Run(
            async () => await store.TryReserveAsync("t", "k", expires, Ct), Ct)));

        Assert.Equal(1, results.Count(r => r.Acquired));
        Assert.All(results.Where(r => !r.Acquired), r => Assert.True(r.Session.IsReservation));
    }

    [Fact]
    public async Task InMemoryStore_TryReserve_ReturnsTheStoredSession_AndReacquiresAnExpiredKey()
    {
        var time = new TestTime();
        var store = new InMemoryFacebookReelSessionStore(time);
        await store.SetAsync("t", "k", new FacebookReelSession("v1", null, true), time.GetUtcNow().AddHours(1), Ct);

        var existing = await store.TryReserveAsync("t", "k", time.GetUtcNow().AddHours(1), Ct);
        Assert.False(existing.Acquired);
        Assert.Equal("v1", existing.Session.VideoId);

        time.Advance(TimeSpan.FromHours(2));
        Assert.True((await store.TryReserveAsync("t", "k", time.GetUtcNow().AddMinutes(1), Ct)).Acquired);
    }

    private sealed class TestTime : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now = _now.Add(by);
    }

    /// <summary>A store written before TryReserveAsync existed: only the three original members.</summary>
    private sealed class LegacyStore : IFacebookReelSessionStore
    {
        private readonly Dictionary<(string, string), FacebookReelSession> _entries = [];

        public ValueTask<FacebookReelSession?> GetAsync(string tenantId, string idempotencyKey, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(_entries.GetValueOrDefault((tenantId, idempotencyKey)));

        public ValueTask SetAsync(string tenantId, string idempotencyKey, FacebookReelSession session, DateTimeOffset expiresAt, CancellationToken cancellationToken = default)
        {
            _entries[(tenantId, idempotencyKey)] = session;
            return ValueTask.CompletedTask;
        }

        public ValueTask RemoveAsync(string tenantId, string idempotencyKey, CancellationToken cancellationToken = default)
        {
            _entries.Remove((tenantId, idempotencyKey));
            return ValueTask.CompletedTask;
        }
    }

    [Fact]
    public async Task LegacyStore_GetsTheDefaultGetThenSetReservation()
    {
        IFacebookReelSessionStore store = new LegacyStore();

        var first = await store.TryReserveAsync("t", "k", DateTimeOffset.UtcNow.AddMinutes(1), Ct);
        var second = await store.TryReserveAsync("t", "k", DateTimeOffset.UtcNow.AddMinutes(1), Ct);

        Assert.True(first.Acquired);
        Assert.False(second.Acquired);
        Assert.True(second.Session.IsReservation);
    }

    private static PublishableContent Reel(string tenant = "tenant-a") => new(
        "facebook", "reel", ["vid-1"],
        PlatformMetadata: new Dictionary<string, string> { ["facebook.format"] = "reel" },
        TenantId: tenant);

    [Fact]
    public async Task Reel_WhileAnotherAttemptHoldsTheKey_IsRetryableAndSendsNothing()
    {
        var store = new InMemoryFacebookReelSessionStore();
        await store.TryReserveAsync("tenant-a", $"{PageId}:idem-1", DateTimeOffset.UtcNow.AddMinutes(5), Ct);
        var handler = new DelegateHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));
        var client = CreateClient(handler, sessions: store);
        var media = new FacebookMedia("vid-1", "video/mp4", 3, null, _ => Task.FromResult<Stream?>(new MemoryStream([1, 2, 3])));

        var result = await client.PublishAsync(Reel(), "idem-1", media, Ct);

        Assert.Equal(FacebookErrorCodes.ReelInProgress, result.ErrorCode);
        Assert.True(result.Retryable);
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task Reel_ConcurrentSameKey_OpensOnlyOneUploadSession()
    {
        var store = new InMemoryFacebookReelSessionStore();
        var startGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var starts = 0;
        var handler = new DelegateHandler(async (request, ct) =>
        {
            var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(ct);
            if (body.Contains("\"upload_phase\":\"start\"", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref starts);
                await startGate.Task.WaitAsync(ct);
                return Json("""{"video_id":"video-1","upload_url":"https://rupload.facebook.com/video-upload/v27.0/video-1"}""");
            }

            if (request.Method == HttpMethod.Get)
            {
                return Json("""{"status":{"video_status":"upload_complete"}}""");
            }

            return Json("""{"success":true}""");
        });
        var client = CreateClient(handler, new MetaOptions { AccessToken = "t", PageId = PageId, ReelPollIntervalSeconds = 0, RequestTimeoutSeconds = 30 }, store);
        FacebookMedia Media() => new("vid-1", "video/mp4", 3, null, _ => Task.FromResult<Stream?>(new MemoryStream([1, 2, 3])));

        var first = client.PublishAsync(Reel(), "idem-1", Media(), Ct);
        while (Volatile.Read(ref starts) == 0)
        {
            await Task.Delay(5, Ct);
        }

        var second = await client.PublishAsync(Reel(), "idem-1", Media(), Ct);
        startGate.SetResult();
        var firstResult = await first;

        Assert.Equal(FacebookErrorCodes.ReelInProgress, second.ErrorCode);
        Assert.True(firstResult.IsSuccess);
        Assert.Equal(1, starts);
    }

    [Fact]
    public async Task Reel_StartFailure_ReleasesTheReservation()
    {
        var store = new InMemoryFacebookReelSessionStore();
        var handler = new DelegateHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest)
        {
            Content = new StringContent("""{"error":{"code":100,"message":"bad"}}""")
        }));
        var client = CreateClient(handler, sessions: store);
        var media = new FacebookMedia("vid-1", "video/mp4", 3, null, _ => Task.FromResult<Stream?>(new MemoryStream([1, 2, 3])));

        var result = await client.PublishAsync(Reel(), "idem-1", media, Ct);

        Assert.False(result.IsSuccess);
        Assert.Null(await store.GetAsync("tenant-a", $"{PageId}:idem-1", Ct));
    }

    [Fact]
    public async Task Reel_SessionIsKeyedByPage_SoTheSameKeyOnAnotherPageOpensItsOwnSession()
    {
        var store = new InMemoryFacebookReelSessionStore();
        var starts = new List<string>();
        var handler = new DelegateHandler((request, _) =>
        {
            var body = request.Content is null ? string.Empty : request.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            if (body.Contains("\"upload_phase\":\"start\"", StringComparison.Ordinal))
            {
                starts.Add(request.RequestUri!.AbsolutePath);
                return Task.FromResult(Json("""{"video_id":"v","upload_url":"https://rupload.facebook.com/video-upload/v27.0/v"}"""));
            }

            return Task.FromResult(request.Method == HttpMethod.Get
                ? Json("""{"status":{"video_status":"upload_complete"}}""")
                : Json("""{"success":true}"""));
        });
        FacebookMedia Media() => new("vid-1", "video/mp4", 3, null, _ => Task.FromResult<Stream?>(new MemoryStream([1, 2, 3])));
        var pageA = CreateClient(handler, new MetaOptions { AccessToken = "t", PageId = "111", ReelPollIntervalSeconds = 0 }, store);
        var pageB = CreateClient(handler, new MetaOptions { AccessToken = "t", PageId = "222", ReelPollIntervalSeconds = 0 }, store);

        Assert.True((await pageA.PublishAsync(Reel(), "same", Media(), Ct)).IsSuccess);
        Assert.True((await pageB.PublishAsync(Reel(), "same", Media(), Ct)).IsSuccess);

        Assert.Equal(["/v27.0/111/video_reels", "/v27.0/222/video_reels"], starts);
    }

    private static HttpResponseMessage Json(string body)
        => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
}
