using System.Net;
using Lari.AI.Core.Generation.Domain;
using Lari.AI.Providers.HeyGen.Configuration;
using Lari.AI.Providers.HeyGen.Media;
using Lari.AI.Testing.Http;

namespace Lari.AI.Providers.HeyGen.Tests;

internal static class HeyGenTestSupport
{
    public const string SignedImage = "https://storage.example.test/face.png?signature=abc123";
    public const string SignedAudio = "https://storage.example.test/speech.mp3?signature=abc123";

    public static HeyGenOptions Options(Action<HeyGenOptions>? configure = null)
    {
        var options = new HeyGenOptions { ApiKey = "secret", PollIntervalSeconds = 0 };
        configure?.Invoke(options);
        return options;
    }

    public static HeyGenTalkingAvatarClient Client(FakeHttpMessageHandler handler, HeyGenOptions? options = null)
        => new(options ?? Options(), new HttpClient(handler));

    public static TalkingAvatarGenerationRequest UrlAudioRequest(bool captions = false)
        => new(ImageUri: SignedImage, AudioUri: SignedAudio, GenerateCaptions: captions);

    public static TalkingAvatarGenerationRequest ScriptRequest()
        => new(ImageUri: SignedImage, ScriptText: "Hello there", VoiceProfileId: "voice-1");

    /// <summary>Answers the whole happy path; <paramref name="status"/> picks the get fixture for the n-th status call.</summary>
    public static FakeHttpMessageHandler Handler(
        Func<int, string>? status = null, string create = "create-image-audio-success.json")
    {
        var statusCalls = 0;
        return new FakeHttpMessageHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Post && path == "/v3/videos")
            {
                return HttpResponses.Json(HttpStatusCode.OK, FixtureFile.ReadText(create));
            }

            if (request.Method == HttpMethod.Post && path == "/v3/assets")
            {
                return HttpResponses.Json(HttpStatusCode.OK, FixtureFile.ReadText("upload-asset-success.json"));
            }

            if (request.Method == HttpMethod.Get && path.StartsWith("/v3/videos/", StringComparison.Ordinal))
            {
                var name = (status ?? (_ => "get-completed.json"))(statusCalls++);
                return HttpResponses.Json(HttpStatusCode.OK, FixtureFile.ReadText(name));
            }

            if (request.RequestUri.Host == "files.heygen.ai")
            {
                return path switch
                {
                    var p when p.EndsWith(".mp4", StringComparison.Ordinal) => HttpResponses.Bytes(FixtureFile.ReadBytes("output.mp4"), "video/mp4"),
                    var p when p.EndsWith(".png", StringComparison.Ordinal) => HttpResponses.Bytes(FixtureFile.ReadBytes("thumb.png"), "image/png"),
                    _ => HttpResponses.Bytes(FixtureFile.ReadBytes("captions.srt"), "application/x-subrip")
                };
            }

            return HttpResponses.Status(HttpStatusCode.NotFound);
        });
    }

    public static GenerationJobHandle StoredHandle(string? resolutionNote = null)
    {
        var data = new Dictionary<string, string> { ["durationSeconds"] = "12" };
        if (resolutionNote is not null)
        {
            data["resolutionNote"] = resolutionNote;
        }

        return new GenerationJobHandle("vid-1", "heygen", null, data);
    }
}
