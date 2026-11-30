using System.Net;
using System.Net.Sockets;
using Lari.AI.Providers.ComfyUi.Concurrency;
using Lari.AI.Providers.ComfyUi.Exceptions;
using Lari.AI.Providers.ComfyUi.Http;
using Lari.AI.Testing.Http;
using Xunit;
using static Lari.AI.Providers.ComfyUi.Tests.ComfyUiTestSupport;

namespace Lari.AI.Providers.ComfyUi.Tests;

public sealed class ComfyUiErrorTests
{
    private static Task<string> ReadText(HttpResponseMessage response, CancellationToken ct) => response.Content.ReadAsStringAsync(ct);

    private static Task<string> GetAsync(ComfyUiRequestSender sender, HttpMessageHandler handler, bool isRead = true)
        => sender.SendAsync(
            () => new HttpRequestMessage(isRead ? HttpMethod.Get : HttpMethod.Post, sender.Url("queue")),
            ReadText,
            isRead,
            TimeSpan.FromSeconds(5),
            CancellationToken.None);

    [Theory]
    [InlineData(400, ComfyUiErrorCategory.InvalidWorkflow, false)]
    [InlineData(422, ComfyUiErrorCategory.InvalidWorkflow, false)]
    [InlineData(401, ComfyUiErrorCategory.Unauthorized, false)]
    [InlineData(403, ComfyUiErrorCategory.Unauthorized, false)]
    [InlineData(404, ComfyUiErrorCategory.NotFound, false)]
    [InlineData(429, ComfyUiErrorCategory.Unavailable, true)]
    [InlineData(502, ComfyUiErrorCategory.Unavailable, true)]
    [InlineData(503, ComfyUiErrorCategory.Unavailable, true)]
    [InlineData(504, ComfyUiErrorCategory.Unavailable, true)]
    [InlineData(500, ComfyUiErrorCategory.Unknown, true)]
    [InlineData(302, ComfyUiErrorCategory.RedirectRefused, false)]
    public async Task MapsStatusToCategoryAndTransience(int status, ComfyUiErrorCategory category, bool transient)
    {
        var handler = new FakeHttpMessageHandler(_ => HttpResponses.Status((HttpStatusCode)status));
        var sender = Sender(handler);

        var failure = await Assert.ThrowsAsync<ComfyUiException>(() => GetAsync(sender, handler, isRead: false));

        Assert.Equal(category, failure.Category);
        Assert.Equal(transient, failure.IsTransient);
        Assert.Equal((HttpStatusCode)status, failure.StatusCode);
    }

    [Fact]
    public async Task NodeErrors_AreSummarizedWithoutEchoingValues()
    {
        var handler = new FakeHttpMessageHandler(_ => HttpResponses.Json(HttpStatusCode.BadRequest, FixtureFile.ReadText("error-node-errors.json")));
        var sender = Sender(handler);

        var failure = await Assert.ThrowsAsync<ComfyUiException>(() => GetAsync(sender, handler, isRead: false));

        Assert.Equal(ComfyUiErrorCategory.InvalidWorkflow, failure.Category);
        Assert.Contains("prompt_outputs_failed_validation", failure.Message);
        Assert.Contains("node 4: value_not_in_list", failure.Message);
        Assert.DoesNotContain("secret-prompt-text", failure.Message);
    }

    [Fact]
    public async Task ErrorBodyThatEchoesTheToken_IsRedacted()
    {
        var handler = new FakeHttpMessageHandler(_ => HttpResponses.Json(
            HttpStatusCode.Unauthorized, $"{{\"error\":\"bad token {Token}\"}}"));
        var sender = Sender(handler);

        var failure = await Assert.ThrowsAsync<ComfyUiException>(() => GetAsync(sender, handler));

        Assert.DoesNotContain(Token, failure.Message);
        Assert.Contains("[redacted]", failure.Message);
    }

    [Fact]
    public async Task MalformedErrorBody_StillClassifiesByStatus()
    {
        var handler = new FakeHttpMessageHandler(_ => HttpResponses.Json(HttpStatusCode.BadRequest, "<html>nope"));
        var sender = Sender(handler);

        var failure = await Assert.ThrowsAsync<ComfyUiException>(() => GetAsync(sender, handler, isRead: false));

        Assert.Equal(ComfyUiErrorCategory.InvalidWorkflow, failure.Category);
    }

    [Fact]
    public async Task Reads_AreRetriedOnATransientFailure_ButNotWrites()
    {
        var calls = 0;
        var handler = new FakeHttpMessageHandler(_ => ++calls < 3
            ? HttpResponses.Status(HttpStatusCode.BadGateway)
            : HttpResponses.Json(HttpStatusCode.OK, "{}"));
        Assert.Equal("{}", await GetAsync(Sender(handler), handler));
        Assert.Equal(3, calls);

        var writes = new FakeHttpMessageHandler(_ => HttpResponses.Status(HttpStatusCode.BadGateway));
        await Assert.ThrowsAsync<ComfyUiException>(() => GetAsync(Sender(writes), writes, isRead: false));
        Assert.Single(writes.Requests);
    }

    [Fact]
    public async Task Reads_GiveUpAfterTheRetryLimit()
    {
        var handler = new FakeHttpMessageHandler(_ => HttpResponses.Status(HttpStatusCode.ServiceUnavailable));

        var failure = await Assert.ThrowsAsync<ComfyUiException>(() => GetAsync(Sender(handler), handler));

        Assert.Equal(ComfyUiRequestSender.MaxReadRetries + 1, handler.Requests.Count);
        Assert.Equal(ComfyUiErrorCategory.Unavailable, failure.Category);
    }

    [Fact]
    public async Task PermanentFailures_AreNeverRetried()
    {
        var handler = new FakeHttpMessageHandler(_ => HttpResponses.Status(HttpStatusCode.Unauthorized));

        await Assert.ThrowsAsync<ComfyUiException>(() => GetAsync(Sender(handler), handler));

        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task ConnectionRefused_OnAWrite_IsKnownNotAccepted_ButOtherNetworkFailuresAreUnknown()
    {
        var refused = new ThrowingHandler(() => new HttpRequestException("refused", new SocketException((int)SocketError.ConnectionRefused)));
        var failure = await Assert.ThrowsAsync<ComfyUiException>(() => GetAsync(Sender(refused), refused, isRead: false));
        Assert.Equal(ComfyUiErrorCategory.Unavailable, failure.Category);
        Assert.False(failure.IsOutcomeUnknown);

        var reset = new ThrowingHandler(() => new HttpRequestException("connection reset"));
        var unknown = await Assert.ThrowsAsync<ComfyUiException>(() => GetAsync(Sender(reset), reset, isRead: false));
        Assert.True(unknown.IsOutcomeUnknown);
        Assert.Equal(1, reset.Calls);
    }

    [Fact]
    public async Task Timeout_OnAWrite_IsOutcomeUnknown_AndNotRetried()
    {
        var handler = new ThrowingHandler(() => new TaskCanceledException("slow"));

        var failure = await Assert.ThrowsAsync<ComfyUiException>(() => GetAsync(Sender(handler), handler, isRead: false));

        Assert.Equal(ComfyUiErrorCategory.Timeout, failure.Category);
        Assert.True(failure.IsOutcomeUnknown);
        Assert.True(failure.IsTransient);
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task CallerCancellation_IsNotMappedToATimeout()
    {
        var handler = new ThrowingHandler(() => new OperationCanceledException());
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var sender = Sender(handler);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sender.SendAsync(
            () => new HttpRequestMessage(HttpMethod.Get, sender.Url("queue")), ReadText, true, TimeSpan.FromSeconds(5), cts.Token));
    }

    [Fact]
    public async Task TokenGoesInTheBearerHeader_NeverInTheUrl()
    {
        var handler = new FakeHttpMessageHandler(_ => HttpResponses.Json(HttpStatusCode.OK, "{}"));

        await GetAsync(Sender(handler), handler);

        var request = Assert.Single(handler.Requests);
        Assert.Equal($"Bearer {Token}", request.Header("Authorization"));
        Assert.DoesNotContain(Token, request.Uri!.ToString());
    }

    [Fact]
    public async Task NoAuthorizationHeader_WhenNoTokenIsConfigured()
    {
        var handler = new FakeHttpMessageHandler(_ => HttpResponses.Json(HttpStatusCode.OK, "{}"));

        await GetAsync(Sender(handler, Options(o => o.AuthToken = string.Empty)), handler);

        Assert.Null(Assert.Single(handler.Requests).Header("Authorization"));
    }

    [Fact]
    public async Task Gate_LimitsConcurrencyPerHost_AndTimesOutAsQueueFull()
    {
        var gate = new ComfyUiConcurrencyGate();
        using var first = await gate.AcquireAsync("http://a:1", 1, TimeSpan.FromSeconds(1), CancellationToken.None);

        var failure = await Assert.ThrowsAsync<ComfyUiException>(
            () => gate.AcquireAsync("http://a:1", 1, TimeSpan.FromMilliseconds(30), CancellationToken.None));
        Assert.Equal(ComfyUiErrorCategory.QueueFull, failure.Category);
        Assert.True(failure.IsTransient);

        // Another host has its own slot.
        using var other = await gate.AcquireAsync("http://b:1", 1, TimeSpan.FromSeconds(1), CancellationToken.None);

        first.Dispose();
        first.Dispose();
        using var again = await gate.AcquireAsync("http://a:1", 1, TimeSpan.FromSeconds(1), CancellationToken.None);
    }

    [Fact]
    public async Task Gate_AllowsAsManyJobsAsTheLimit()
    {
        var gate = new ComfyUiConcurrencyGate();
        using var one = await gate.AcquireAsync("h", 2, TimeSpan.FromSeconds(1), CancellationToken.None);
        using var two = await gate.AcquireAsync("h", 2, TimeSpan.FromSeconds(1), CancellationToken.None);

        await Assert.ThrowsAsync<ComfyUiException>(() => gate.AcquireAsync("h", 2, TimeSpan.Zero, CancellationToken.None));
    }
}
