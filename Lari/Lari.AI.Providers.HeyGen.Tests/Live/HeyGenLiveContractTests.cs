using Lari.AI.Providers.HeyGen.Assets;
using Lari.AI.Providers.HeyGen.Configuration;
using Lari.AI.Testing.Http;
using Xunit;

namespace Lari.AI.Providers.HeyGen.Tests.Live;

/// <summary>
/// Opt-in live contract test against the real HeyGen API. Skipped unless <c>LARI_TEST_LIVE_HEYGEN=1</c> and
/// <c>LARI_TEST_LIVE_HEYGEN_API_KEY</c> are set. Caps: <c>LARI_TEST_LIVE_HEYGEN_MAX_COST_USD</c> (default 0.05) and
/// <c>LARI_TEST_LIVE_HEYGEN_MAX_SECONDS</c> (default 60).
/// Smoke scenario: upload one 1x1 PNG as an asset and expect an asset id back. This checks the key, the base URL and
/// the multipart contract without creating a video, so it spends no render credits (estimated 0 USD). HeyGen has no
/// cancel call, so no video is ever created here.
/// </summary>
public sealed class HeyGenLiveContractTests
{
    private const decimal EstimatedCostUsd = 0m;

    private static readonly byte[] OnePixelPng = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg==");

    [Fact]
    public async Task UploadsATinyAssetAndReceivesAnAssetId()
    {
        var settings = LiveContractSettings.FromEnvironment("heygen");
        var gate = settings.Evaluate(EstimatedCostUsd);
        Assert.SkipUnless(gate.CanRun, gate.SkipReason);

        using var limit = settings.CreateTimeLimit();
        using var http = new HttpClient();
        var assets = new HeyGenAssetClient(new HeyGenOptions { ApiKey = settings.ApiKey }, http);

        var assetId = await assets.UploadAsync(OnePixelPng, "image/png", "lari-live-smoke.png", null, limit.Token);

        Assert.False(string.IsNullOrWhiteSpace(assetId));
    }
}
