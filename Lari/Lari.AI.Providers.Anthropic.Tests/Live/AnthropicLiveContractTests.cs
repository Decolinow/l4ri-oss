using Xunit;

namespace Lari.AI.Providers.Anthropic.Tests.Live;

/// <summary>
/// Opt-in live contract suite against the real Anthropic Messages API. Without
/// <c>LARI_TEST_LIVE_ANTHROPIC=1</c> and <c>LARI_TEST_LIVE_ANTHROPIC_API_KEY</c> every test is skipped, never failed.
/// Required for a live run: <c>LARI_TEST_LIVE_ANTHROPIC_MODEL</c> (for example <c>claude-haiku-5-5</c>). Optional:
/// <c>LARI_TEST_LIVE_ANTHROPIC_MAX_COST_USD</c> (default 0.25, enforced by the suite's own cost guard, which stops
/// before a call that could pass it), <c>_MAX_SECONDS</c> (default 60 per scenario, 120 for thinking), <c>_STEPS</c>
/// (base steps always run; extras: cache, cache1h, thinking, errors, modelb; <c>all</c>; <c>readonly</c>), <c>_MODEL_B</c>,
/// <c>_BASE_URL</c> (https only), <c>_WORKSPACE_ID</c>, <c>_MAX_RETRIES</c> (default 0).
/// <c>LARI_TEST_LIVE_ANTHROPIC_DRYRUN=1</c> runs every step against a local fake upstream with a fake key and no network.
/// The key is read from the environment only and redacted from everything the suite prints. See docs/operations/live-provider-tests.md.
/// </summary>
public sealed class AnthropicLiveContractTests
{
    private const decimal BaseEstimateUsd = 0.01m;
    private const decimal ExtraEstimateUsd = 0.03m;

    [Fact]
    public async Task ListsModels() => await AnthropicLiveScenarios.ListsModels(LiveRun.Begin(LiveSteps.Models, 0m));

    [Fact]
    public async Task AnswersAShortPrompt() => await AnthropicLiveScenarios.AnswersAShortPrompt(LiveRun.Begin(LiveSteps.Completion, BaseEstimateUsd));

    [Fact]
    public async Task StreamsAShortAnswer() => await AnthropicLiveScenarios.StreamsAShortAnswer(LiveRun.Begin(LiveSteps.Streaming, BaseEstimateUsd));

    [Fact]
    public async Task CallsATool() => await AnthropicLiveScenarios.CallsATool(LiveRun.Begin(LiveSteps.Tools, BaseEstimateUsd));

    [Fact]
    public async Task ForcedToolChoiceFollowsTheModel() => await AnthropicLiveScenarios.ForcedToolChoiceFollowsTheModel(LiveRun.Begin(LiveSteps.ModelB, ExtraEstimateUsd));

    [Fact]
    public async Task ReportsCacheUsage() => await AnthropicLiveScenarios.ReportsCacheUsage(LiveRun.Begin(LiveSteps.Cache, ExtraEstimateUsd));

    [Fact]
    public async Task ReportsOneHourCacheUsage() => await AnthropicLiveScenarios.ReportsOneHourCacheUsage(LiveRun.Begin(LiveSteps.Cache1h, ExtraEstimateUsd));

    [Fact]
    public async Task StreamsAndReplaysThinking() => await AnthropicLiveScenarios.StreamsAndReplaysThinking(LiveRun.Begin(LiveSteps.Thinking, ExtraEstimateUsd));

    [Fact]
    public async Task RejectsAnUnknownModel() => await AnthropicLiveScenarios.RejectsAnUnknownModel(LiveRun.Begin(LiveSteps.Errors, 0m));

    [Fact]
    public async Task RejectsABadKey() => await AnthropicLiveScenarios.RejectsABadKey(LiveRun.Begin(LiveSteps.Errors, 0m));

    [Fact]
    public void CountsTokens()
        => Assert.Skip("Not run: token counting (POST /v1/messages/count_tokens) is not implemented, there is no ICountTokens port. Record it as Not run.");
}
