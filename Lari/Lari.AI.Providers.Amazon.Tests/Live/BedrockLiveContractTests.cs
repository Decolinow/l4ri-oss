using Lari.AI.LiveSuites;
using Xunit;

namespace Lari.AI.Providers.Amazon.Tests.Live;

/// <summary>
/// Opt-in live contract suite against AWS Bedrock. Bedrock has no single API key: the live run uses the
/// standard AWS credential chain or a named profile (a role or user limited to Bedrock invoke and list permissions, in a
/// dedicated account with a budget alert). Without <c>LARI_TEST_LIVE_BEDROCK=1</c> every test is skipped, never failed.
/// Required for a live run: <c>LARI_TEST_LIVE_BEDROCK_REGION</c> and <c>_MODEL</c> (an enabled model id or inference
/// profile). Optional: <c>_PROFILE</c> (maps to <c>BedrockOptions.ProfileName</c>), <c>_EMBED_MODEL</c> (the embedding
/// scenario is skipped without it), <c>_NO_ACCESS_MODEL</c> (a model id the account cannot use, for the bad-credential
/// scenario), <c>_MAX_COST_USD</c> (default 0.05), <c>_MAX_SECONDS</c> (default 60 per scenario), <c>_STEPS</c> (models,
/// completion, streaming, tools, embeddings, errors, all, readonly). <c>LARI_TEST_LIVE_BEDROCK_DRYRUN=1</c> runs every
/// scenario against in-process fakes of the SDK clients (not a fake HTTP upstream: the SDK signs its requests and streams a
/// binary event stream) with no network and no credentials. Account ids and ARNs are redacted from everything the suite
/// prints. See docs/operations/live-provider-tests.md.
/// </summary>
public sealed class BedrockLiveContractTests
{
    [Fact]
    public async Task ListsModels()
        => await ChatLiveScenarios.ListsModels(BedrockLiveRun.Begin(BedrockSteps.Models, 0m).Target());

    [Fact]
    public async Task AnswersAShortPrompt()
        => await ChatLiveScenarios.AnswersAShortPrompt(BedrockLiveRun.Begin(BedrockSteps.Completion, ChatLiveScenarios.ChatEstimateUsd).Target());

    [Fact]
    public async Task StreamsAShortAnswer()
        => await ChatLiveScenarios.StreamsAShortAnswer(BedrockLiveRun.Begin(BedrockSteps.Streaming, ChatLiveScenarios.ChatEstimateUsd).Target());

    [Fact]
    public async Task CallsATool()
        => await ChatLiveScenarios.CallsATool(BedrockLiveRun.Begin(BedrockSteps.Tools, ChatLiveScenarios.ChatEstimateUsd).Target());

    [Fact]
    public async Task EmbedsOneString()
        => await ChatLiveScenarios.EmbedsOneString(BedrockLiveRun.Begin(BedrockSteps.Embeddings, ChatLiveScenarios.EmbedEstimateUsd, "EMBED_MODEL").Target());

    [Fact]
    public async Task RejectsABadCredential()
    {
        var run = BedrockLiveRun.Begin(BedrockSteps.Errors, 0m);
        await LiveXunit.RunAsync(run.Suite, "6 RejectsABadCredential", 0m, run.RejectsABadCredentialAsync);
    }
}
