using Lari.AI.LiveSuites;
using Xunit;

namespace Lari.AI.Providers.OpenAI.Tests.Live;

/// <summary>
/// Opt-in live contract suite against the real OpenAI API for speech and image generation; the OpenAI
/// package has no chat client). Without <c>LARI_TEST_LIVE_OPENAI=1</c> and <c>LARI_TEST_LIVE_OPENAI_API_KEY</c> every test is
/// skipped, never failed. Required per scenario: <c>LARI_TEST_LIVE_OPENAI_SPEECH_MODEL</c> (the cheapest text-to-speech model
/// you accept) and <c>LARI_TEST_LIVE_OPENAI_IMAGE_MODEL</c>. Optional: <c>_IMAGE_COST_USD</c> (the declared cost of the image,
/// default 0.05, so the scenario skips itself when the cap is lower), <c>_MAX_COST_USD</c> (default 0.05, which fits the
/// image or the speech scenario but not both: raise it to 0.10 to run both), <c>_MAX_SECONDS</c> (default 60 per
/// scenario), <c>_STEPS</c> (speech, image, errors, all, readonly), <c>_BASE_URL</c> (https only).
/// <c>LARI_TEST_LIVE_OPENAI_DRYRUN=1</c> runs every scenario against a local fake on an <c>.invalid</c> host with a fake key and
/// no network. The key is read from the environment only and redacted from everything the suite prints. See
/// docs/operations/live-provider-tests.md.
/// </summary>
public sealed class OpenAILiveContractTests
{
    [Fact]
    public async Task SynthesizesAShortPhrase()
    {
        var run = OpenAILiveRun.Begin(OpenAISteps.Speech, OpenAILiveRun.SpeechEstimateUsd, "SPEECH_MODEL");
        await LiveXunit.RunAsync(run.Suite, "1 SynthesizesAShortPhrase", OpenAILiveRun.SpeechEstimateUsd, run.SynthesizeOnePhraseAsync);
    }

    [Fact]
    public async Task GeneratesOneSmallImage()
    {
        var run = OpenAILiveRun.Begin(OpenAISteps.Image, null, "IMAGE_MODEL");
        await LiveXunit.RunAsync(run.Suite, "2 GeneratesOneSmallImage", run.ImageEstimateUsd, run.GenerateOneSmallImageAsync);
    }

    [Fact]
    public async Task RejectsABadKey()
    {
        var run = OpenAILiveRun.Begin(OpenAISteps.Errors, 0m);
        await LiveXunit.RunAsync(run.Suite, "3 RejectsABadKey", 0m, run.RejectsABadKeyAsync);
    }
}
