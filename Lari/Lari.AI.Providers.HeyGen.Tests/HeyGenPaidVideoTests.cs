using System.Net;
using Lari.AI.Providers.HeyGen.Exceptions;
using Lari.AI.Testing.Http;
using Xunit;
using static Lari.AI.Providers.HeyGen.Tests.HeyGenTestSupport;

namespace Lari.AI.Providers.HeyGen.Tests;

/// <summary>A submitted video is paid: a failed status check or a failed extra must not lose it.</summary>
public sealed class HeyGenPaidVideoTests
{
    [Fact]
    public async Task OneDroppedStatusCheckDoesNotAbortTheVideo()
    {
        var handler = Failing(request => IsStatus(request), times: 1, () => new HttpRequestException("connection reset"));

        var result = await Client(handler).GenerateAsync(UrlAudioRequest(), TestContext.Current.CancellationToken);

        Assert.NotEmpty(result.Video.Content);
        Assert.Single(handler.Requests, r => r.Method == HttpMethod.Post);
    }

    [Fact]
    public async Task StatusChecksThatKeepFailingGiveBackTheHandleOfTheVideo()
    {
        var handler = Failing(request => IsStatus(request), int.MaxValue, () => new HttpRequestException("connection reset"));

        var error = await Assert.ThrowsAsync<HeyGenException>(
            () => Client(handler).GenerateAsync(UrlAudioRequest(), TestContext.Current.CancellationToken));

        Assert.NotNull(error.Handle);
        Assert.True(error.IsOutcomeUnknown);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AThumbnailThatBreaksOrTimesOutLeavesThePaidVideo(bool timeout)
    {
        var handler = Failing(
            request => request.RequestUri!.AbsolutePath.EndsWith(".png", StringComparison.Ordinal),
            int.MaxValue,
            () => timeout ? new TaskCanceledException("too slow") : new IOException("broken"));

        var result = await Client(handler).GenerateAsync(UrlAudioRequest(), TestContext.Current.CancellationToken);

        Assert.NotEmpty(result.Video.Content);
        Assert.Null(result.Video.Thumbnail);
    }

    [Fact]
    public async Task AHugeStatusAnswerIsRefused()
    {
        var handler = new FakeHttpMessageHandler(_ => HttpResponses.Json(
            HttpStatusCode.OK, "{\"data\":{\"status\":\"processing\",\"note\":\"" + new string('x', 5_000_000) + "\"}}"));

        await Assert.ThrowsAsync<InvalidDataException>(() => Client(handler).GetStatusAsync(StoredHandle(), TestContext.Current.CancellationToken));
    }

    private static bool IsStatus(HttpRequestMessage request)
        => request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath.StartsWith("/v3/videos/", StringComparison.Ordinal);

    private static FakeHttpMessageHandler Failing(Func<HttpRequestMessage, bool> matches, int times, Func<Exception> failure)
    {
        var inner = new HttpMessageInvoker(Handler());
        var failed = 0;
        return new FakeHttpMessageHandler(request =>
        {
            if (matches(request) && failed < times)
            {
                failed++;
                throw failure();
            }

            return inner.SendAsync(new HttpRequestMessage(request.Method, request.RequestUri), CancellationToken.None).GetAwaiter().GetResult();
        });
    }
}
