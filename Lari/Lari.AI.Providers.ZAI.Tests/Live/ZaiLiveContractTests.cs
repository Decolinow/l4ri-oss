using Lari.AI.LiveSuites;
using Xunit;

namespace Lari.AI.Providers.ZAI.Tests.Live;

/// <summary>
/// Opt-in live contract suite against the real Z.AI API. Without
/// <c>LARI_TEST_LIVE_ZAI=1</c> and <c>LARI_TEST_LIVE_ZAI_API_KEY</c> every test is skipped, never failed.
/// Required for a live run: <c>LARI_TEST_LIVE_ZAI_MODEL</c> (the cheapest chat model you choose; a free model is fine).
/// Optional: <c>_EMBED_MODEL</c> (the embedding scenario is skipped without it), <c>_TOOLS=1</c> (the tool scenario; set it
/// only if the chat model supports tool calling), <c>_MAX_COST_USD</c> (default 0.05), <c>_MAX_SECONDS</c> (default 60 per
/// scenario), <c>_STEPS</c> (models, completion, streaming, tools, embeddings, errors, all, readonly), <c>_BASE_URL</c> (https only).
/// <c>LARI_TEST_LIVE_ZAI_DRYRUN=1</c> runs every scenario against a local fake upstream with a fake key and no network.
/// The key is read from the environment only and redacted from everything the suite prints. See docs/operations/live-provider-tests.md.
/// </summary>
public sealed class ZaiLiveContractTests
{
    [Fact]
    public async Task ListsModels()
        => await ChatLiveScenarios.ListsModels(ZaiLiveRun.Begin(ZaiSteps.Models, 0m, "MODEL").Target());

    [Fact]
    public async Task AnswersAShortPrompt()
        => await ChatLiveScenarios.AnswersAShortPrompt(ZaiLiveRun.Begin(ZaiSteps.Completion, ChatLiveScenarios.ChatEstimateUsd, "MODEL").Target());

    [Fact]
    public async Task StreamsAShortAnswer()
        => await ChatLiveScenarios.StreamsAShortAnswer(ZaiLiveRun.Begin(ZaiSteps.Streaming, ChatLiveScenarios.ChatEstimateUsd, "MODEL").Target());

    [Fact]
    public async Task CallsATool()
        => await ChatLiveScenarios.CallsATool(ZaiLiveRun.Begin(ZaiSteps.Tools, ChatLiveScenarios.ChatEstimateUsd, "MODEL", "TOOLS").Target());

    [Fact]
    public async Task EmbedsOneString()
        => await ChatLiveScenarios.EmbedsOneString(ZaiLiveRun.Begin(ZaiSteps.Embeddings, ChatLiveScenarios.EmbedEstimateUsd, "MODEL", "EMBED_MODEL").Target());

    [Fact]
    public async Task RejectsABadKey()
        => await ChatLiveScenarios.RejectsABadKey(ZaiLiveRun.Begin(ZaiSteps.Errors, 0m, "MODEL").Target());
}
