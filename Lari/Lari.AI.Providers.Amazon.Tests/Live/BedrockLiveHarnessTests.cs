using Lari.AI.Core.Shared.Errors;
using Lari.AI.LiveSuites;
using Lari.AI.Testing.Http;
using Microsoft.Extensions.AI;
using Xunit;

namespace Lari.AI.Providers.Amazon.Tests.Live;

/// <summary>
/// Offline tests of the Bedrock live suite itself. They always run (no credentials, no network, no process environment):
/// the dry run executes every scenario against in-process fakes of the SDK clients, and the guards of the shared
/// <see cref="LiveSuite"/> (gate, cost cap, steps, redaction of account ids and ARNs) are checked directly.
/// </summary>
public sealed class BedrockLiveHarnessTests
{
    private static Func<string, string?> Env(params (string Name, string Value)[] values)
        => name => values.Where(v => v.Name == name).Select(v => v.Value).FirstOrDefault();

    private static (string, string)[] Identity(params (string, string)[] extra)
        => [("LARI_TEST_LIVE_BEDROCK", "1"), ("LARI_TEST_LIVE_BEDROCK_REGION", "eu-west-1"), ("LARI_TEST_LIVE_BEDROCK_MODEL", "some.model-v1"), .. extra];

    [Fact]
    public async Task TheDryRunPassesEveryScenarioOverTheInProcessFakesWithTheDefaultCap()
    {
        var run = BedrockLiveRun.Create(Env(("LARI_TEST_LIVE_BEDROCK_DRYRUN", "1")));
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
        var run = BedrockLiveRun.Create(Env(("LARI_TEST_LIVE_BEDROCK_DRYRUN", "1"), ("LARI_TEST_LIVE_BEDROCK_MAX_COST_USD", "0.000001")));

        Assert.False(run.Suite.Gate("completion", 0.005m, "REGION").CanRun);
        await Assert.ThrowsAsync<LiveStopException>(() => run.Suite.RunAsync("2 AnswersAShortPrompt", 0.005m, async s =>
        {
            using var chat = run.CreateChat();
            await chat.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], cancellationToken: s.Token);
        }));

        Assert.Equal(0, run.Calls.Count);
        Assert.Equal(0m, run.Suite.Spent);
    }

    [Fact]
    public async Task TheFakeRefusesAModelTheAccountCannotUseAndTheAdapterMapsIt()
    {
        var run = BedrockLiveRun.Create(Env(("LARI_TEST_LIVE_BEDROCK_DRYRUN", "1")));
        using var chat = run.CreateChat(run.NoAccessModel);

        var error = await Assert.ThrowsAsync<LariException>(
            () => chat.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(LariErrorCategory.Unauthorized, error.Category);
    }

    [Fact]
    public void ThereIsNoKeyAndTheGateNamesTheMissingIdentityVariable()
    {
        var off = BedrockLiveRun.Create(Env()).Suite;
        var noRegion = BedrockLiveRun.Create(Env(("LARI_TEST_LIVE_BEDROCK", "1"), ("LARI_TEST_LIVE_BEDROCK_MODEL", "m"))).Suite;
        var noModel = BedrockLiveRun.Create(Env(("LARI_TEST_LIVE_BEDROCK", "1"), ("LARI_TEST_LIVE_BEDROCK_REGION", "eu-west-1"))).Suite;
        var ready = BedrockLiveRun.Create(Env(Identity())).Suite;

        Assert.Contains("LARI_TEST_LIVE_BEDROCK=1", off.Gate("completion", 0.005m, BedrockLiveRun.Identity).SkipReason);
        Assert.Contains("LARI_TEST_LIVE_BEDROCK_REGION", noRegion.Gate("completion", 0.005m, BedrockLiveRun.Identity).SkipReason);
        Assert.Contains("LARI_TEST_LIVE_BEDROCK_MODEL", noModel.Gate("completion", 0.005m, BedrockLiveRun.Identity).SkipReason);
        Assert.Contains("LARI_TEST_LIVE_BEDROCK_EMBED_MODEL", ready.Gate("embeddings", 0.002m, [.. BedrockLiveRun.Identity, "EMBED_MODEL"]).SkipReason);
        Assert.True(ready.Gate("completion", 0.005m, BedrockLiveRun.Identity).CanRun, "No API key is needed: the credentials come from the AWS credential chain.");
    }

    [Fact]
    public void TheCapIsCheckedWithoutAKeyAndStepsAreSelectable()
    {
        var low = BedrockLiveRun.Create(Env(Identity(("LARI_TEST_LIVE_BEDROCK_MAX_COST_USD", "0.003")))).Suite;
        var readOnly = BedrockLiveRun.Create(Env(Identity(("LARI_TEST_LIVE_BEDROCK_STEPS", "readonly")))).Suite;

        Assert.Contains("LARI_TEST_LIVE_BEDROCK_MAX_COST_USD", low.Gate("completion", 0.005m, BedrockLiveRun.Identity).SkipReason);
        Assert.True(low.Gate("models", 0m, BedrockLiveRun.Identity).CanRun);
        Assert.True(readOnly.Gate("errors", 0m, BedrockLiveRun.Identity).CanRun);
        Assert.False(readOnly.Gate("completion", 0.005m, BedrockLiveRun.Identity).CanRun);
        Assert.Throws<InvalidOperationException>(() => BedrockLiveRun.Create(Env(Identity(("LARI_TEST_LIVE_BEDROCK_STEPS", "complettion")))));
    }

    [Fact]
    public void AccountIdsArnsAccessKeyIdsAndTheProfileAreRedactedFromEverythingPrinted()
    {
        var suite = BedrockLiveRun.Create(Env(Identity(("LARI_TEST_LIVE_BEDROCK_PROFILE", "lari-test-profile")))).Suite;
        var accessKeyId = "ASIA" + "ABCDEFGHIJKLMNOP";

        var text = suite.Redact($"profile lari-test-profile; key {accessKeyId}; account 123456789012; arn:aws:bedrock:eu-west-1:123456789012:inference-profile/x");

        Assert.DoesNotContain("lari-test-profile", text);
        Assert.DoesNotContain("ASIA", text);
        Assert.DoesNotContain("123456789012", text);
        Assert.DoesNotContain("arn:aws", text);
    }

    [Fact]
    public void TheDryRunNeverBuildsARealClient()
    {
        var run = BedrockLiveRun.Create(Env(("LARI_TEST_LIVE_BEDROCK_DRYRUN", "1"), ("LARI_TEST_LIVE_BEDROCK_PROFILE", "a-real-profile")));

        // A real client would consult the credential chain and the named profile; the dry run injects fakes instead, so this
        // succeeds on a machine with no AWS configuration at all.
        using var chat = run.CreateChat();
        Assert.Equal("amazon-bedrock", chat.Metadata.ProviderName);
        Assert.Equal(0, run.Calls.Count);
    }
}
