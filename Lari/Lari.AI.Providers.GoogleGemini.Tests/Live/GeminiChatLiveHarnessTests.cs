using Lari.AI.LiveSuites;
using Lari.AI.Testing.Http;
using Xunit;

namespace Lari.AI.Providers.GoogleGemini.Tests.Live;

/// <summary>
/// Offline tests of the Gemini chat live suite itself. They always run (no key, no network, no process environment): the
/// dry run executes every scenario against the fake upstream, and the guards of the shared <see cref="LiveSuite"/> (gate,
/// cost cap, steps, key sources, no path to a real host) are checked directly.
/// </summary>
public sealed class GeminiChatLiveHarnessTests
{
    private const string TestKey = "AIzaSyFAKEKEY0123456789abcdef";

    private static Func<string, string?> Env(params (string Name, string Value)[] values)
        => name => values.Where(v => v.Name == name).Select(v => v.Value).FirstOrDefault();

    private static GeminiChatLiveRun DryRun(params (string, string)[] extra)
        => GeminiChatLiveRun.Create(Env([("LARI_TEST_LIVE_GEMINI_CHAT_DRYRUN", "1"), .. extra]));

    [Fact]
    public async Task TheDryRunPassesEveryScenarioOverTheFakeUpstreamWithTheDefaultCap()
    {
        var run = DryRun();
        var target = run.Target();

        await ChatLiveScenarios.ListsModels(target);
        await ChatLiveScenarios.AnswersAShortPrompt(target);
        await ChatLiveScenarios.StreamsAShortAnswer(target);
        await ChatLiveScenarios.CallsATool(target);
        await GeminiChatLiveRun.AnswersWithAJsonSchema(run);
        await ChatLiveScenarios.EmbedsOneString(target);
        await ChatLiveScenarios.RejectsABadKey(target);

        Assert.Equal(0.05m, run.Suite.MaxCostUsd);
        Assert.True(run.Suite.Spent > 0 && run.Suite.Spent <= run.Suite.MaxCostUsd, "The default cap must fit a whole default run.");
        Assert.NotEmpty(run.Fake!.Requests);
        Assert.All(run.Fake.Requests, r => Assert.EndsWith(LiveSuite.FakeHostSuffix, r.Uri!.Host));
        Assert.All(run.Fake.Requests, r => Assert.DoesNotContain("key=", r.Uri!.Query));
        Assert.Equal(run.Fake.Requests.Count, run.Suite.RequestCount);
    }

    [Fact]
    public async Task ATinyCapSendsNoRequestAtAll()
    {
        var run = DryRun(("LARI_TEST_LIVE_GEMINI_CHAT_MAX_COST_USD", "0.000001"));
        var target = run.Target();

        Assert.False(run.Suite.Gate("completion", 0.005m).CanRun);
        await Assert.ThrowsAsync<LiveStopException>(() => run.Suite.RunAsync("2 AnswersAShortPrompt", 0.005m, _ => target.CreateChat(null)
            .GetResponseAsync([new Microsoft.Extensions.AI.ChatMessage(Microsoft.Extensions.AI.ChatRole.User, "hi")])));

        Assert.Empty(run.Fake!.Requests);
        Assert.Equal(0m, run.Suite.Spent);
    }

    [Fact]
    public void WithoutTheSwitchOrAKeyEveryScenarioIsSkippedAndEitherKeyVariableEnablesIt()
    {
        var off = GeminiChatLiveRun.Create(Env()).Suite;
        var noKey = GeminiChatLiveRun.Create(Env(("LARI_TEST_LIVE_GEMINI_CHAT", "1"))).Suite;
        var viaGeminiKey = GeminiChatLiveRun.Create(Env(("LARI_TEST_LIVE_GEMINI_CHAT", "1"), ("GEMINI_API_KEY", TestKey)));
        var viaSpecificKey = GeminiChatLiveRun.Create(Env(("LARI_TEST_LIVE_GEMINI_CHAT", "1"), ("LARI_TEST_LIVE_GEMINI_CHAT_API_KEY", TestKey)));
        var geminiKeyWithoutSwitch = GeminiChatLiveRun.Create(Env(("GEMINI_API_KEY", TestKey))).Suite;

        Assert.Contains("LARI_TEST_LIVE_GEMINI_CHAT=1", off.Gate("completion", 0.005m).SkipReason);
        Assert.Contains("LARI_TEST_LIVE_GEMINI_CHAT=1", geminiKeyWithoutSwitch.Gate("completion", 0.005m).SkipReason);
        Assert.Contains("LARI_TEST_LIVE_GEMINI_CHAT_API_KEY", noKey.Gate("completion", 0.005m).SkipReason);
        Assert.True(viaGeminiKey.Suite.Gate("completion", 0.005m).CanRun);
        Assert.True(viaSpecificKey.Suite.Gate("completion", 0.005m).CanRun);
        Assert.Equal(TestKey, viaGeminiKey.Suite.ApiKey);
        Assert.Equal(GeminiOptionsDefaults.ChatModel, viaGeminiKey.Model);
        Assert.Equal(GeminiOptionsDefaults.EmbeddingModel, viaGeminiKey.EmbedModel);
        Assert.DoesNotContain(TestKey, noKey.Gate("completion", 0.005m).SkipReason);
    }

    [Fact]
    public void StepsAreSelectableAndATypoFailsLoudly()
    {
        var readOnly = GeminiChatLiveRun.Create(Env(
            ("LARI_TEST_LIVE_GEMINI_CHAT", "1"), ("GEMINI_API_KEY", TestKey), ("LARI_TEST_LIVE_GEMINI_CHAT_STEPS", "readonly"))).Suite;

        Assert.True(readOnly.Gate("models", 0m).CanRun);
        Assert.True(readOnly.Gate("errors", 0m).CanRun);
        Assert.False(readOnly.Gate("structured", 0.005m).CanRun);
        Assert.Throws<InvalidOperationException>(() => GeminiChatLiveRun.Create(Env(
            ("LARI_TEST_LIVE_GEMINI_CHAT", "1"), ("LARI_TEST_LIVE_GEMINI_CHAT_STEPS", "structred"))));
    }

    [Fact]
    public async Task TheDryRunHasNoPathToARealHostAndNeverUsesTheRealKey()
    {
        var run = DryRun(("GEMINI_API_KEY", TestKey));

        Assert.Equal(LiveSuite.FakeKey, run.Suite.ApiKey);
        using var http = new HttpClient(run.Suite.CreateHandler(() => run.Fake!));
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(
            () => http.GetAsync("https://generativelanguage.googleapis.com/v1beta/models", TestContext.Current.CancellationToken));
        Assert.Contains("only hosts ending in '.invalid'", refused.Message);
        Assert.Empty(run.Fake!.Requests);
    }
}

/// <summary>The defaults of the module, named once for the harness tests.</summary>
internal static class GeminiOptionsDefaults
{
    public const string ChatModel = Lari.AI.Providers.GoogleGemini.Configuration.GeminiOptions.DefaultChatModel;
    public const string EmbeddingModel = Lari.AI.Providers.GoogleGemini.Configuration.GeminiOptions.DefaultEmbeddingModel;
}
