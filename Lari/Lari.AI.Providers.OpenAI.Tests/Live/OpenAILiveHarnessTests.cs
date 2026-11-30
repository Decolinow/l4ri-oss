using Lari.AI.LiveSuites;
using Lari.AI.Testing.Http;
using Xunit;

namespace Lari.AI.Providers.OpenAI.Tests.Live;

/// <summary>
/// Offline tests of the OpenAI live suite itself. They always run (no key, no network, no process environment): the dry run
/// executes every scenario against the fake upstream, and the guards of the shared <see cref="LiveSuite"/> (gate, cost cap,
/// the declared image cost, steps, redaction, no path to a real host) are checked directly.
/// </summary>
public sealed class OpenAILiveHarnessTests
{
    private const string TestKey = "test-key-0123456789abcdef";

    private static Func<string, string?> Env(params (string Name, string Value)[] values)
        => name => values.Where(v => v.Name == name).Select(v => v.Value).FirstOrDefault();

    private static (string, string)[] Enabled(params (string, string)[] extra)
        => [("LARI_TEST_LIVE_OPENAI", "1"), ("LARI_TEST_LIVE_OPENAI_API_KEY", TestKey), .. extra];

    private static async Task RunAllAsync(OpenAILiveRun run)
    {
        await LiveXunit.RunAsync(run.Suite, "1 SynthesizesAShortPhrase", OpenAILiveRun.SpeechEstimateUsd, run.SynthesizeOnePhraseAsync);
        await LiveXunit.RunAsync(run.Suite, "2 GeneratesOneSmallImage", run.ImageEstimateUsd, run.GenerateOneSmallImageAsync);
        await LiveXunit.RunAsync(run.Suite, "3 RejectsABadKey", 0m, run.RejectsABadKeyAsync);
    }

    [Fact]
    public async Task TheDryRunPassesEveryScenarioOverTheFakeUpstreamWithTheCapOfTheRunbook()
    {
        var run = OpenAILiveRun.Create(Env(("LARI_TEST_LIVE_OPENAI_DRYRUN", "1"), ("LARI_TEST_LIVE_OPENAI_MAX_COST_USD", "0.10")));

        await RunAllAsync(run);

        Assert.Equal(0.06m, run.Suite.Spent);
        Assert.NotEmpty(run.Fake!.Requests);
        Assert.All(run.Fake.Requests, r => Assert.EndsWith(LiveSuite.FakeHostSuffix, r.Uri!.Host));
        Assert.Equal(run.Fake.Requests.Count, run.Suite.RequestCount);
    }

    [Fact]
    public async Task TheDefaultCapFitsTheImageOrTheSpeechScenarioButNotBothAndTheSecondOneStopsWithoutARequest()
    {
        var run = OpenAILiveRun.Create(Env(("LARI_TEST_LIVE_OPENAI_DRYRUN", "1")));

        await run.Suite.RunAsync("2 GeneratesOneSmallImage", run.ImageEstimateUsd, run.GenerateOneSmallImageAsync);
        var requestsAfterTheImage = run.Fake!.Requests.Count;
        await Assert.ThrowsAsync<LiveStopException>(() => run.Suite.RunAsync("1 SynthesizesAShortPhrase", OpenAILiveRun.SpeechEstimateUsd, run.SynthesizeOnePhraseAsync));

        Assert.Equal(0.05m, run.Suite.Spent);
        Assert.Equal(requestsAfterTheImage, run.Fake.Requests.Count);
    }

    [Fact]
    public async Task ATinyCapSendsNoRequestAtAll()
    {
        var run = OpenAILiveRun.Create(Env(("LARI_TEST_LIVE_OPENAI_DRYRUN", "1"), ("LARI_TEST_LIVE_OPENAI_MAX_COST_USD", "0.000001")));

        Assert.False(run.Suite.Gate("speech", OpenAILiveRun.SpeechEstimateUsd, "SPEECH_MODEL").CanRun);
        await Assert.ThrowsAsync<LiveStopException>(() => run.Suite.RunAsync("1 SynthesizesAShortPhrase", OpenAILiveRun.SpeechEstimateUsd, run.SynthesizeOnePhraseAsync));

        Assert.Empty(run.Fake!.Requests);
        Assert.Equal(0m, run.Suite.Spent);
    }

    [Fact]
    public void TheImageCostIsDeclaredAndASmallerCapSkipsTheImageScenario()
    {
        var defaults = OpenAILiveRun.Create(Env(Enabled(("LARI_TEST_LIVE_OPENAI_IMAGE_MODEL", "img"))));
        var dear = OpenAILiveRun.Create(Env(Enabled(("LARI_TEST_LIVE_OPENAI_IMAGE_MODEL", "img"), ("LARI_TEST_LIVE_OPENAI_IMAGE_COST_USD", "0.20"))));
        var bad = OpenAILiveRun.Create(Env(Enabled(("LARI_TEST_LIVE_OPENAI_IMAGE_COST_USD", "lots"))));

        Assert.Equal(0.05m, defaults.ImageEstimateUsd);
        Assert.True(defaults.Suite.Gate("image", defaults.ImageEstimateUsd, "IMAGE_MODEL").CanRun);
        Assert.Equal(0.20m, dear.ImageEstimateUsd);
        Assert.Contains("LARI_TEST_LIVE_OPENAI_MAX_COST_USD", dear.Suite.Gate("image", dear.ImageEstimateUsd, "IMAGE_MODEL").SkipReason);
        Assert.Equal(0.05m, bad.ImageEstimateUsd);
    }

    [Fact]
    public void WithoutTheSwitchTheKeyOrTheModelEveryScenarioIsSkippedWithAReasonThatNamesTheVariable()
    {
        var off = OpenAILiveRun.Create(Env()).Suite;
        var noKey = OpenAILiveRun.Create(Env(("LARI_TEST_LIVE_OPENAI", "1"), ("LARI_TEST_LIVE_OPENAI_SPEECH_MODEL", "tts"))).Suite;
        var noSpeech = OpenAILiveRun.Create(Env(Enabled())).Suite;
        var noImage = OpenAILiveRun.Create(Env(Enabled(("LARI_TEST_LIVE_OPENAI_SPEECH_MODEL", "tts")))).Suite;

        Assert.Contains("LARI_TEST_LIVE_OPENAI=1", off.Gate("speech", 0.01m, "SPEECH_MODEL").SkipReason);
        Assert.Contains("LARI_TEST_LIVE_OPENAI_API_KEY", noKey.Gate("speech", 0.01m, "SPEECH_MODEL").SkipReason);
        Assert.Contains("LARI_TEST_LIVE_OPENAI_SPEECH_MODEL", noSpeech.Gate("speech", 0.01m, "SPEECH_MODEL").SkipReason);
        Assert.Contains("LARI_TEST_LIVE_OPENAI_IMAGE_MODEL", noImage.Gate("image", 0.05m, "IMAGE_MODEL").SkipReason);
        Assert.True(noImage.Gate("speech", 0.01m, "SPEECH_MODEL").CanRun);
        Assert.DoesNotContain(TestKey, noSpeech.Gate("speech", 0.01m, "SPEECH_MODEL").SkipReason);
    }

    [Fact]
    public void StepsAreSelectableAndATypoFailsLoudly()
    {
        var readOnly = OpenAILiveRun.Create(Env(Enabled(("LARI_TEST_LIVE_OPENAI_STEPS", "readonly")))).Suite;

        Assert.True(readOnly.Gate("errors", 0m).CanRun);
        Assert.False(readOnly.Gate("speech", 0.01m).CanRun);
        Assert.Throws<InvalidOperationException>(() => OpenAILiveRun.Create(Env(Enabled(("LARI_TEST_LIVE_OPENAI_STEPS", "speach")))));
    }

    [Fact]
    public async Task TheDryRunHasNoPathToARealHostAndNeverUsesTheRealKey()
    {
        var run = OpenAILiveRun.Create(Env(Enabled(("LARI_TEST_LIVE_OPENAI_DRYRUN", "1"), ("LARI_TEST_LIVE_OPENAI_BASE_URL", "https://api.openai.com/v1"))));
        using var http = new HttpClient(run.Suite.CreateHandler(() => run.Fake!));

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(
            () => http.GetAsync("https://api.openai.com/v1/models", TestContext.Current.CancellationToken));

        Assert.True(run.Suite.DryRun);
        Assert.Equal(LiveSuite.FakeKey, run.Suite.ApiKey);
        Assert.Contains("only hosts ending in '.invalid'", refused.Message);
        Assert.Empty(run.Fake!.Requests);
        Assert.Equal(OpenAILiveRun.DryBaseUrl, run.Suite.BaseUrl("https://api.openai.com/v1", OpenAILiveRun.DryBaseUrl));
    }

    [Fact]
    public void ANonHttpsBaseUrlIsRefusedInALiveRun()
    {
        var live = OpenAILiveRun.Create(Env(Enabled(("LARI_TEST_LIVE_OPENAI_BASE_URL", "http://example.invalid/v1"))));

        Assert.Throws<InvalidOperationException>(() => live.Suite.BaseUrl("https://api.openai.com/v1", OpenAILiveRun.DryBaseUrl));
    }

    [Fact]
    public void TheImageSignatureCheckRecognisesPngJpegAndWebpAndNothingElse()
    {
        Assert.Equal("png", OpenAILiveRun.ImageSignature([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]));
        Assert.Equal("jpeg", OpenAILiveRun.ImageSignature([0xFF, 0xD8, 0xFF, 0xE0]));
        Assert.Equal("webp", OpenAILiveRun.ImageSignature("RIFF1234WEBPVP8 "u8.ToArray()));
        Assert.Null(OpenAILiveRun.ImageSignature("<html>not an image</html>"u8.ToArray()));
    }
}
