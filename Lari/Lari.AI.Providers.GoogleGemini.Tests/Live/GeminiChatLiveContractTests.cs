using Lari.AI.LiveSuites;
using Xunit;

namespace Lari.AI.Providers.GoogleGemini.Tests.Live;

/// <summary>
/// Opt-in live contract suite against the Gemini API for chat and embeddings (the module <c>google-gemini</c>). Without
/// <c>LARI_TEST_LIVE_GEMINI_CHAT=1</c> and a key every test is skipped, never failed. The key is read from
/// <c>LARI_TEST_LIVE_GEMINI_CHAT_API_KEY</c> or, when unset, <c>GEMINI_API_KEY</c>; use the key of a project with billing
/// enabled and a spending limit (the free tier uses the prompts to improve Google products). Optional:
/// <c>LARI_TEST_LIVE_GEMINI_CHAT_MODEL</c> (default the module default), <c>_EMBED_MODEL</c> (default gemini-embedding-001),
/// <c>_MAX_COST_USD</c> (default 0.05), <c>_MAX_SECONDS</c> (default 60 per scenario), <c>_STEPS</c> (models, completion,
/// streaming, tools, structured, embeddings, errors, all, readonly), <c>_BASE_URL</c> (https only).
/// <c>LARI_TEST_LIVE_GEMINI_CHAT_DRYRUN=1</c> runs every scenario against a local fake upstream with a fake key and no
/// network. See docs/operations/live-provider-tests.md. The media suite is <see cref="GeminiLiveContractTests"/>.
/// </summary>
public sealed class GeminiChatLiveContractTests
{
    [Fact]
    public async Task ListsModels()
        => await ChatLiveScenarios.ListsModels(GeminiChatLiveRun.Begin(GeminiChatSteps.Models, 0m).Target());

    [Fact]
    public async Task AnswersAShortPrompt()
        => await ChatLiveScenarios.AnswersAShortPrompt(GeminiChatLiveRun.Begin(GeminiChatSteps.Completion, ChatLiveScenarios.ChatEstimateUsd).Target());

    [Fact]
    public async Task StreamsAShortAnswer()
        => await ChatLiveScenarios.StreamsAShortAnswer(GeminiChatLiveRun.Begin(GeminiChatSteps.Streaming, ChatLiveScenarios.ChatEstimateUsd).Target());

    [Fact]
    public async Task CallsATool()
        => await ChatLiveScenarios.CallsATool(GeminiChatLiveRun.Begin(GeminiChatSteps.Tools, ChatLiveScenarios.ChatEstimateUsd).Target());

    [Fact]
    public async Task AnswersWithAJsonSchema()
        => await GeminiChatLiveRun.AnswersWithAJsonSchema(GeminiChatLiveRun.Begin(GeminiChatSteps.Structured, ChatLiveScenarios.ChatEstimateUsd));

    [Fact]
    public async Task EmbedsOneString()
        => await ChatLiveScenarios.EmbedsOneString(GeminiChatLiveRun.Begin(GeminiChatSteps.Embeddings, ChatLiveScenarios.EmbedEstimateUsd).Target());

    [Fact]
    public async Task RejectsABadKey()
        => await ChatLiveScenarios.RejectsABadKey(GeminiChatLiveRun.Begin(GeminiChatSteps.Errors, 0m).Target());
}
