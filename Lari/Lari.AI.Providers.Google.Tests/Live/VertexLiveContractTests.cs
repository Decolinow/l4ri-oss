using Lari.AI.LiveSuites;
using Xunit;

namespace Lari.AI.Providers.Google.Tests.Live;

/// <summary>
/// Opt-in live contract suite against Google Vertex AI. Vertex AI has no API key: the live run uses the
/// Application Default Credentials of the machine (a service account limited to the Vertex AI user role, in a dedicated
/// project with a budget alert). Without <c>LARI_TEST_LIVE_VERTEX=1</c> every test is skipped, never failed. Required for a
/// live run: <c>LARI_TEST_LIVE_VERTEX_PROJECT_ID</c>, <c>_LOCATION</c> and <c>_MODEL</c>. Optional: <c>_EMBED_MODEL</c> (the
/// embedding scenario is skipped without it), <c>_MAX_COST_USD</c> (default 0.05), <c>_MAX_SECONDS</c> (default 60 per
/// scenario), <c>_STEPS</c> (models, completion, streaming, tools, embeddings, errors, all, readonly).
/// <c>LARI_TEST_LIVE_VERTEX_DRYRUN=1</c> runs every scenario against in-process fakes of the SDK clients (not a fake HTTP
/// upstream: the SDK speaks gRPC) with no network and no credentials. The project id is redacted from everything the suite
/// prints. See docs/operations/live-provider-tests.md.
/// </summary>
public sealed class VertexLiveContractTests
{
    [Fact]
    public async Task ListsModels()
        => await ChatLiveScenarios.ListsModels(VertexLiveRun.Begin(VertexSteps.Models, 0m).Target());

    [Fact]
    public async Task AnswersAShortPrompt()
        => await ChatLiveScenarios.AnswersAShortPrompt(VertexLiveRun.Begin(VertexSteps.Completion, ChatLiveScenarios.ChatEstimateUsd).Target());

    [Fact]
    public async Task StreamsAShortAnswer()
        => await ChatLiveScenarios.StreamsAShortAnswer(VertexLiveRun.Begin(VertexSteps.Streaming, ChatLiveScenarios.ChatEstimateUsd).Target());

    [Fact]
    public async Task CallsATool()
        => await ChatLiveScenarios.CallsATool(VertexLiveRun.Begin(VertexSteps.Tools, ChatLiveScenarios.ChatEstimateUsd).Target());

    [Fact]
    public async Task EmbedsOneString()
        => await ChatLiveScenarios.EmbedsOneString(VertexLiveRun.Begin(VertexSteps.Embeddings, ChatLiveScenarios.EmbedEstimateUsd, "EMBED_MODEL").Target());

    [Fact]
    public async Task RejectsABadCredential()
    {
        var run = VertexLiveRun.Begin(VertexSteps.Errors, 0m);
        await LiveXunit.RunAsync(run.Suite, "6 RejectsABadCredential", 0m, run.RejectsABadCredentialAsync);
    }
}
