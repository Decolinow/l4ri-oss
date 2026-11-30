using Lari.AI.Core.Generation.Domain;
using Lari.AI.Providers.GoogleGemini.Configuration;
using Lari.AI.Providers.GoogleGemini.Media;
using Lari.AI.Core.Generation.Download;
using Lari.AI.Testing.Http;
using Xunit;

namespace Lari.AI.Providers.GoogleGemini.Tests.Live;

/// <summary>
/// Opt-in live contract tests against the real Gemini API. They are skipped unless <c>LARI_TEST_LIVE_GEMINI=1</c> and
/// <c>LARI_TEST_LIVE_GEMINI_API_KEY</c> (the key of a paid-plan project) are set. Caps: <c>LARI_TEST_LIVE_GEMINI_MAX_COST_USD</c>
/// (default 0.05) and <c>LARI_TEST_LIVE_GEMINI_MAX_SECONDS</c> (default 60; a video needs a larger value). The image scenario
/// costs about 0.04 USD and fits the default cap; the video scenario costs about 0.07 USD and is skipped until the cap is
/// raised on purpose. The calls keep the module defaults, so the service stores nothing. Set
/// <c>LARI_TEST_LIVE_GEMINI_IMAGE_API=generate-content</c> to run the image scenario against that surface.
/// </summary>
public sealed class GeminiLiveContractTests
{
    private const decimal ImageCostUsd = 0.04m;
    private const decimal VideoCostUsd = 0.07m;

    [Fact]
    public async Task GeneratesAnImage()
    {
        var settings = LiveContractSettings.FromEnvironment("gemini");
        var gate = settings.Evaluate(ImageCostUsd);
        Assert.SkipUnless(gate.CanRun, gate.SkipReason);

        using var limit = settings.CreateTimeLimit();
        using var http = new HttpClient(SafeMediaHttpHandler.Create()) { Timeout = Timeout.InfiniteTimeSpan };
        var options = new GeminiOptions { ApiKey = settings.ApiKey };
        if (string.Equals(Environment.GetEnvironmentVariable("LARI_TEST_LIVE_GEMINI_IMAGE_API"), "generate-content", StringComparison.OrdinalIgnoreCase))
        {
            options.ImageApi = GeminiImageApi.GenerateContent;
        }

        var client = new GeminiImageClient(options, http);

        var result = await client.GenerateAsync(
            new ImageGenerationRequest("A plain blue square on a white background, flat illustration", [], "1:1"),
            limit.Token);

        var image = Assert.Single(result.Images);
        Assert.NotEmpty(image.Content);
        Assert.StartsWith("image/", image.ContentType);
        Assert.False(string.IsNullOrWhiteSpace(image.ProviderRequestId));
        Assert.NotNull(image.Usage);
    }

    [Fact]
    public async Task GeneratesAShortVideoAndReportsItsAudioTrack()
    {
        var settings = LiveContractSettings.FromEnvironment("gemini");
        var gate = settings.Evaluate(VideoCostUsd);
        Assert.SkipUnless(gate.CanRun, gate.SkipReason);

        using var limit = settings.CreateTimeLimit();
        using var http = new HttpClient(SafeMediaHttpHandler.Create()) { Timeout = Timeout.InfiniteTimeSpan };
        var client = new GeminiVideoClient(
            new GeminiOptions { ApiKey = settings.ApiKey, VideoResolution = "360p", MaxDurationSeconds = 3 }, http);

        var result = await client.GenerateAsync(
            new VideoGenerationRequest("A paper boat drifting on calm water, no people", [], 3, "9:16"), limit.Token);

        Assert.NotEmpty(result.Video.Content);
        Assert.Equal("video/mp4", result.Video.ContentType);
        Assert.NotNull(result.Video.HasAudioTrack);
    }
}
