using Lari.AI.LiveSuites;
using Lari.AI.Testing.Http;
using Microsoft.Extensions.AI;
using Xunit;

namespace Lari.AI.Providers.Google.Tests.Live;

/// <summary>
/// Offline tests of the Vertex AI live suite itself. They always run (no credentials, no network, no process environment):
/// the dry run executes every scenario against in-process fakes of the SDK clients, and the guards of the shared
/// <see cref="LiveSuite"/> (gate, cost cap, steps, redaction of the project id) are checked directly.
/// </summary>
public sealed class VertexLiveHarnessTests
{
    private const string RealProject = "my-real-test-project-4711";

    private static Func<string, string?> Env(params (string Name, string Value)[] values)
        => name => values.Where(v => v.Name == name).Select(v => v.Value).FirstOrDefault();

    private static (string, string)[] Identity(params (string, string)[] extra)
        => [("LARI_TEST_LIVE_VERTEX", "1"), ("LARI_TEST_LIVE_VERTEX_PROJECT_ID", RealProject), ("LARI_TEST_LIVE_VERTEX_LOCATION", "somewhere-1"),
            ("LARI_TEST_LIVE_VERTEX_MODEL", "some-model"), .. extra];

    [Fact]
    public async Task TheDryRunPassesEveryScenarioOverTheInProcessFakesWithTheDefaultCap()
    {
        var run = VertexLiveRun.Create(Env(("LARI_TEST_LIVE_VERTEX_DRYRUN", "1")));
        var target = run.Target();

        await ChatLiveScenarios.ListsModels(target);
        await ChatLiveScenarios.AnswersAShortPrompt(target);
        await ChatLiveScenarios.StreamsAShortAnswer(target);
        await ChatLiveScenarios.CallsATool(target);
        await ChatLiveScenarios.EmbedsOneString(target);
        await LiveXunit.RunAsync(run.Suite, "6 RejectsABadCredential", 0m, run.RejectsABadCredentialAsync);

        Assert.Equal(0.05m, run.Suite.MaxCostUsd);
        Assert.True(run.Suite.Spent > 0 && run.Suite.Spent <= run.Suite.MaxCostUsd);
        Assert.True(run.Calls.Count >= 8, "The in-process fakes served too few calls.");
        Assert.False(run.Suite.UsesApiKey);
        Assert.Equal(0, run.Suite.RequestCount);
    }

    [Fact]
    public async Task ATinyCapMakesNoCallAtAll()
    {
        var run = VertexLiveRun.Create(Env(("LARI_TEST_LIVE_VERTEX_DRYRUN", "1"), ("LARI_TEST_LIVE_VERTEX_MAX_COST_USD", "0.000001")));

        Assert.False(run.Suite.Gate("completion", 0.005m, "PROJECT_ID").CanRun);
        await Assert.ThrowsAsync<LiveStopException>(() => run.Suite.RunAsync("2 AnswersAShortPrompt", 0.005m, async s =>
        {
            using var chat = run.CreateChat();
            await chat.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], cancellationToken: s.Token);
        }));

        Assert.Equal(0, run.Calls.Count);
        Assert.Equal(0m, run.Suite.Spent);
    }

    [Fact]
    public void ThereIsNoKeyAndTheGateNamesTheMissingIdentityVariable()
    {
        var off = VertexLiveRun.Create(Env()).Suite;
        var noProject = VertexLiveRun.Create(Env(("LARI_TEST_LIVE_VERTEX", "1"), ("LARI_TEST_LIVE_VERTEX_LOCATION", "x"), ("LARI_TEST_LIVE_VERTEX_MODEL", "m"))).Suite;
        var noLocation = VertexLiveRun.Create(Env(("LARI_TEST_LIVE_VERTEX", "1"), ("LARI_TEST_LIVE_VERTEX_PROJECT_ID", RealProject), ("LARI_TEST_LIVE_VERTEX_MODEL", "m"))).Suite;
        var noModel = VertexLiveRun.Create(Env(("LARI_TEST_LIVE_VERTEX", "1"), ("LARI_TEST_LIVE_VERTEX_PROJECT_ID", RealProject), ("LARI_TEST_LIVE_VERTEX_LOCATION", "x"))).Suite;
        var ready = VertexLiveRun.Create(Env(Identity())).Suite;

        Assert.Contains("LARI_TEST_LIVE_VERTEX=1", off.Gate("completion", 0.005m, VertexLiveRun.Identity).SkipReason);
        Assert.Contains("LARI_TEST_LIVE_VERTEX_PROJECT_ID", noProject.Gate("completion", 0.005m, VertexLiveRun.Identity).SkipReason);
        Assert.Contains("LARI_TEST_LIVE_VERTEX_LOCATION", noLocation.Gate("completion", 0.005m, VertexLiveRun.Identity).SkipReason);
        Assert.Contains("LARI_TEST_LIVE_VERTEX_MODEL", noModel.Gate("completion", 0.005m, VertexLiveRun.Identity).SkipReason);
        Assert.Contains("LARI_TEST_LIVE_VERTEX_EMBED_MODEL", ready.Gate("embeddings", 0.002m, [.. VertexLiveRun.Identity, "EMBED_MODEL"]).SkipReason);
        Assert.True(ready.Gate("completion", 0.005m, VertexLiveRun.Identity).CanRun, "No API key is needed: the credentials come from Application Default Credentials.");
        Assert.DoesNotContain(RealProject, noModel.Gate("completion", 0.005m, VertexLiveRun.Identity).SkipReason);
    }

    [Fact]
    public void TheCapIsCheckedWithoutAKeyAndStepsAreSelectable()
    {
        var low = VertexLiveRun.Create(Env(Identity(("LARI_TEST_LIVE_VERTEX_MAX_COST_USD", "0.003")))).Suite;
        var readOnly = VertexLiveRun.Create(Env(Identity(("LARI_TEST_LIVE_VERTEX_STEPS", "readonly")))).Suite;

        Assert.Contains("LARI_TEST_LIVE_VERTEX_MAX_COST_USD", low.Gate("completion", 0.005m, VertexLiveRun.Identity).SkipReason);
        Assert.True(low.Gate("models", 0m, VertexLiveRun.Identity).CanRun);
        Assert.True(readOnly.Gate("errors", 0m, VertexLiveRun.Identity).CanRun);
        Assert.False(readOnly.Gate("completion", 0.005m, VertexLiveRun.Identity).CanRun);
        Assert.Throws<InvalidOperationException>(() => VertexLiveRun.Create(Env(Identity(("LARI_TEST_LIVE_VERTEX_STEPS", "complettion")))));
    }

    [Fact]
    public void TheProjectIdAndTokensAreRedactedFromEverythingPrinted()
    {
        var suite = VertexLiveRun.Create(Env(Identity())).Suite;
        var token = "ya29" + ".A0ARrdaM-fake-token-for-redaction";

        var text = suite.Redact($"Permission denied on {RealProject}; token {token}; account 123456789012; arn:aws:iam::123456789012:role/x");

        Assert.DoesNotContain(RealProject, text);
        Assert.DoesNotContain("ya29", text);
        Assert.DoesNotContain("123456789012", text);
        Assert.DoesNotContain("arn:aws", text);
    }

    [Fact]
    public async Task ScenarioFailuresDoNotCarryTheProjectId()
    {
        var run = VertexLiveRun.Create(Env(("LARI_TEST_LIVE_VERTEX_DRYRUN", "1")));
        var error = new Grpc.Core.RpcException(new Grpc.Core.Status(Grpc.Core.StatusCode.PermissionDenied, $"denied for {run.Project}"));

        var failure = await Assert.ThrowsAsync<LiveScenarioException>(() => run.Suite.RunAsync("leak", 0m, _ => throw error));

        Assert.DoesNotContain(run.Project, failure.Message);
    }
}
