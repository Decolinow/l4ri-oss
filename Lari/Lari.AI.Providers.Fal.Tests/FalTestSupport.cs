using System.Net;
using Lari.AI.Providers.Fal.Configuration;
using Lari.AI.Providers.Fal.Media;
using Lari.AI.Testing.Http;

namespace Lari.AI.Providers.Fal.Tests;

internal static class FalTestSupport
{
    public const string ModelPath = "/fal-ai/kling-video/v2.6/pro/image-to-video";
    public const string StatusPath = "/fal-ai/kling-video/requests/req-123/status";
    public const string ResultPath = "/fal-ai/kling-video/requests/req-123";
    public const string CancelPath = "/fal-ai/kling-video/requests/req-123/cancel";
    public const string SignedImage = "https://storage.example.test/start.png?signature=abc123";

    public static FalOptions Options(Action<FalOptions>? configure = null)
    {
        var options = new FalOptions { ApiKey = "secret", PollIntervalSeconds = 0 };
        configure?.Invoke(options);
        return options;
    }

    public static FalKlingImageToVideoClient Client(FakeHttpMessageHandler handler, FalOptions? options = null)
        => new(options ?? Options(), new HttpClient(handler));

    /// <summary>Answers the whole happy path; <paramref name="status"/> picks the status fixture for the n-th status call.</summary>
    public static FakeHttpMessageHandler Handler(Func<int, string>? status = null)
    {
        var statusCalls = 0;
        return new FakeHttpMessageHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Post && path == ModelPath)
            {
                return HttpResponses.Json(HttpStatusCode.OK, FixtureFile.ReadText("submit-success.json"));
            }

            if (path == StatusPath)
            {
                var name = (status ?? (_ => "status-completed.json"))(statusCalls++);
                return HttpResponses.Json(HttpStatusCode.OK, FixtureFile.ReadText(name));
            }

            if (path == ResultPath)
            {
                return HttpResponses.Json(HttpStatusCode.OK, FixtureFile.ReadText("result-success.json"));
            }

            if (request.RequestUri.Host == "v3.fal.media")
            {
                return HttpResponses.Bytes(FixtureFile.ReadBytes("output.mp4"), "video/mp4");
            }

            return HttpResponses.Status(HttpStatusCode.NotFound);
        });
    }
}
