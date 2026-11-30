using Lari.AI.Core.Generation.Domain;
using Lari.AI.Providers.Fal.Configuration;
using Lari.AI.Providers.Fal.Media;
using Lari.AI.Testing.Http;
using Xunit;

namespace Lari.AI.Providers.Fal.Tests.Live;

/// <summary>
/// Opt-in live contract test against the real fal queue API. Skipped unless <c>LARI_TEST_LIVE_FAL=1</c> and
/// <c>LARI_TEST_LIVE_FAL_API_KEY</c> are set. Also needs <c>LARI_TEST_LIVE_FAL_IMAGE_URL</c>, a signed https URL of a
/// start image. Caps: <c>LARI_TEST_LIVE_FAL_MAX_COST_USD</c> (default 0.05) and <c>LARI_TEST_LIVE_FAL_MAX_SECONDS</c>
/// (default 60). A 5-second render can cost about 0.50 USD if cancelling is too late, so the default cap skips this
/// scenario until the cap is raised on purpose.
/// Smoke scenario: submit one 5-second image-to-video render, check that the queue handle and status work, then cancel
/// it at once. The render is never awaited or downloaded.
/// </summary>
public sealed class FalLiveContractTests
{
    private const decimal EstimatedCostUsd = 0.50m;

    [Fact]
    public async Task SubmitsARenderAndCancelsIt()
    {
        var settings = LiveContractSettings.FromEnvironment("fal");
        var gate = settings.Evaluate(EstimatedCostUsd);
        var imageUrl = Environment.GetEnvironmentVariable("LARI_TEST_LIVE_FAL_IMAGE_URL");
        Assert.SkipUnless(gate.CanRun, gate.SkipReason);
        Assert.SkipWhen(string.IsNullOrWhiteSpace(imageUrl), "Set LARI_TEST_LIVE_FAL_IMAGE_URL to a signed https image URL.");

        using var limit = settings.CreateTimeLimit();
        using var http = new HttpClient();
        var client = new FalKlingImageToVideoClient(new FalOptions { ApiKey = settings.ApiKey }, http);

        var handle = await client.SubmitAsync(
            new VideoImageGenerationRequest("A slow push-in", [], "image/png", 5, null, imageUrl),
            null,
            limit.Token);
        try
        {
            Assert.False(string.IsNullOrWhiteSpace(handle.ProviderRequestId));
            var status = await client.GetStatusAsync(handle, limit.Token);
            Assert.NotEqual(GenerationJobState.Failed, status.State);
        }
        finally
        {
            // Always try to stop the billable work, even when an assertion failed.
            await client.CancelAsync(handle, CancellationToken.None);
        }
    }
}
