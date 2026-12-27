using System.Net;
using Lari.AI.Core.Generation.Domain;
using Lari.AI.Providers.Fal.Exceptions;
using Lari.AI.Testing.Http;
using Xunit;
using static Lari.AI.Providers.Fal.Tests.FalTestSupport;

namespace Lari.AI.Providers.Fal.Tests;

/// <summary>A submitted render is paid: a failed status check must not lose it.</summary>
public sealed class FalPaidRenderTests
{
    private static VideoImageGenerationRequest Request() => new("A slow push-in", [], "image/png", 5, null, SignedImage);

    [Fact]
    public async Task OneDroppedStatusCheckDoesNotAbortTheRender()
    {
        var handler = Dropping(times: 1);

        var result = await Client(handler).GenerateFromImageAsync(Request(), TestContext.Current.CancellationToken);

        Assert.NotEmpty(result.Video.Content);
        Assert.Single(handler.Requests, r => r.Method == HttpMethod.Post);
    }

    [Fact]
    public async Task StatusChecksThatKeepFailingGiveBackTheHandleOfTheRender()
    {
        var error = await Assert.ThrowsAsync<FalException>(
            () => Client(Dropping(times: int.MaxValue)).GenerateFromImageAsync(Request(), TestContext.Current.CancellationToken));

        Assert.Equal("req-123", error.Handle?.ProviderRequestId);
        Assert.True(error.IsOutcomeUnknown);
    }

    [Fact]
    public async Task AHugeStatusAnswerIsRefused()
    {
        var handler = new FakeHttpMessageHandler(_ => HttpResponses.Json(
            HttpStatusCode.OK, "{\"status\":\"IN_PROGRESS\",\"logs\":\"" + new string('x', 5_000_000) + "\"}"));
        var stored = new GenerationJobHandle("req-123", "fal", null, new Dictionary<string, string> { ["statusUrl"] = "https://queue.fal.run" + StatusPath });

        await Assert.ThrowsAsync<InvalidDataException>(() => Client(handler).GetStatusAsync(stored, TestContext.Current.CancellationToken));
    }

    private static FakeHttpMessageHandler Dropping(int times)
    {
        var inner = Handler();
        var client = new HttpMessageInvoker(inner);
        var dropped = 0;
        return new FakeHttpMessageHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath == StatusPath && dropped < times)
            {
                dropped++;
                throw new HttpRequestException("connection reset");
            }

            return client.SendAsync(new HttpRequestMessage(request.Method, request.RequestUri), CancellationToken.None).GetAwaiter().GetResult();
        });
    }
}
