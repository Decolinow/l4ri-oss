using Lari.AI.LiveSuites;
using Xunit;

namespace Lari.AI.Providers.Pollinations.Tests.Live;

/// <summary>
/// Opt-in live contract suite against the real Pollinations API. Without
/// <c>LARI_TEST_LIVE_POLLINATIONS=1</c> and <c>LARI_TEST_LIVE_POLLINATIONS_API_KEY</c> every test is skipped, never failed.
/// Required for a live run: <c>LARI_TEST_LIVE_POLLINATIONS_MODEL</c> (the cheapest chat model you choose; a free model is fine).
/// Optional: <c>_EMBED_MODEL</c> (the embedding scenario is skipped without it), <c>_IMAGE_MODEL</c> and <c>_SPEECH_MODEL</c>
/// (override the adapter defaults of the image and speech scenarios) (the tool scenario runs by default because the guide lists
/// tool-call payloads for Pollinations; drop <c>tools</c> from <c>_STEPS</c> if the chat model cannot call tools), <c>_MAX_COST_USD</c> (default 0.05), <c>_MAX_SECONDS</c> (default 60 per
/// scenario), <c>_STEPS</c> (models, completion, streaming, tools, embeddings, errors, image, speech, all, readonly); video is not part of the suite, <c>_BASE_URL</c> (https only).
/// <c>LARI_TEST_LIVE_POLLINATIONS_DRYRUN=1</c> runs every scenario against a local fake upstream with a fake key and no network.
/// The key is read from the environment only and redacted from everything the suite prints. See docs/operations/live-provider-tests.md.
/// </summary>
public sealed class PollinationsLiveContractTests
{
    [Fact]
    public async Task ListsModels()
        => await ChatLiveScenarios.ListsModels(PollinationsLiveRun.Begin(PollinationsSteps.Models, 0m, "MODEL").Target());

    [Fact]
    public async Task AnswersAShortPrompt()
        => await ChatLiveScenarios.AnswersAShortPrompt(PollinationsLiveRun.Begin(PollinationsSteps.Completion, ChatLiveScenarios.ChatEstimateUsd, "MODEL").Target());

    [Fact]
    public async Task StreamsAShortAnswer()
        => await ChatLiveScenarios.StreamsAShortAnswer(PollinationsLiveRun.Begin(PollinationsSteps.Streaming, ChatLiveScenarios.ChatEstimateUsd, "MODEL").Target());

    [Fact]
    public async Task CallsATool()
        => await ChatLiveScenarios.CallsATool(PollinationsLiveRun.Begin(PollinationsSteps.Tools, ChatLiveScenarios.ChatEstimateUsd, "MODEL").Target());

    [Fact]
    public async Task EmbedsOneString()
        => await ChatLiveScenarios.EmbedsOneString(PollinationsLiveRun.Begin(PollinationsSteps.Embeddings, ChatLiveScenarios.EmbedEstimateUsd, "MODEL", "EMBED_MODEL").Target());

    [Fact]
    public async Task GeneratesOneSmallImage()
    {
        var run = PollinationsLiveRun.Begin(PollinationsSteps.Image, PollinationsLiveRun.ImageEstimateUsd, "MODEL");
        await LiveXunit.RunAsync(run.Suite, "7 GeneratesOneSmallImage", PollinationsLiveRun.ImageEstimateUsd, run.GenerateOneSmallImageAsync);
    }

    [Fact]
    public async Task SynthesizesAShortPhrase()
    {
        var run = PollinationsLiveRun.Begin(PollinationsSteps.Speech, PollinationsLiveRun.SpeechEstimateUsd, "MODEL");
        await LiveXunit.RunAsync(run.Suite, "8 SynthesizesAShortPhrase", PollinationsLiveRun.SpeechEstimateUsd, run.SynthesizeOnePhraseAsync);
    }

    [Fact]
    public async Task RejectsABadKey()
        => await ChatLiveScenarios.RejectsABadKey(PollinationsLiveRun.Begin(PollinationsSteps.Errors, 0m, "MODEL").Target());
}
