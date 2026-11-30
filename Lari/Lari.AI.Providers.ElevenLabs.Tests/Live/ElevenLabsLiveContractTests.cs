using Lari.AI.Core.Generation.Domain;
using Lari.AI.Providers.ElevenLabs.Configuration;
using Lari.AI.Providers.ElevenLabs.Speech;
using Lari.AI.Testing.Http;
using Xunit;

namespace Lari.AI.Providers.ElevenLabs.Tests.Live;

/// <summary>
/// Opt-in live contract test against the real ElevenLabs API. Skipped unless
/// <c>LARI_TEST_LIVE_ELEVENLABS=1</c> and <c>LARI_TEST_LIVE_ELEVENLABS_API_KEY</c> are set. Also needs
/// <c>LARI_TEST_LIVE_ELEVENLABS_VOICE_ID</c>. Caps: <c>LARI_TEST_LIVE_ELEVENLABS_MAX_COST_USD</c> (default 0.05) and
/// <c>LARI_TEST_LIVE_ELEVENLABS_MAX_SECONDS</c> (default 60).
/// Smoke scenario: synthesize a 2-word text once and expect non-trivial audio back. Worst case about 0.01 USD.
/// </summary>
public sealed class ElevenLabsLiveContractTests
{
    private const decimal EstimatedCostUsd = 0.01m;

    [Fact]
    public async Task SynthesizesAShortPhrase()
    {
        var settings = LiveContractSettings.FromEnvironment("elevenlabs");
        var gate = settings.Evaluate(EstimatedCostUsd);
        var voiceId = Environment.GetEnvironmentVariable("LARI_TEST_LIVE_ELEVENLABS_VOICE_ID");
        Assert.SkipUnless(gate.CanRun, gate.SkipReason);
        Assert.SkipWhen(string.IsNullOrWhiteSpace(voiceId), "Set LARI_TEST_LIVE_ELEVENLABS_VOICE_ID to a voice id.");

        using var limit = settings.CreateTimeLimit();
        using var http = new HttpClient();
        var client = new ElevenLabsSpeechSynthesisClient(
            new ElevenLabsOptions { ApiKey = settings.ApiKey, DefaultVoiceId = voiceId!, MaxRetries = 0 },
            http);

        var result = await client.SynthesizeAsync(new SpeechSynthesisRequest("Hello there."), limit.Token);

        Assert.True(result.Content!.Length >= 1024);
        Assert.StartsWith("audio/", result.ContentType);
        Assert.Equal("elevenlabs", result.ProviderName);
    }
}
