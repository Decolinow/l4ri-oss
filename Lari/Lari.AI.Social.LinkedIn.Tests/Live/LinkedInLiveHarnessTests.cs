using Lari.AI.LiveSuites;
using Lari.AI.Testing.Http;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Social.LinkedIn.Tests.Live;

/// <summary>
/// Offline tests of the LinkedIn live suite itself. They always run (no token, no network, no process environment): the dry
/// run executes every scenario against the fake LinkedIn API, and the guards (gate, steps, action budget, public-post
/// confirmation, host refusal through the dependency injection container, redaction) are checked directly.
/// </summary>
public sealed class LinkedInLiveHarnessTests
{
    private const string TestToken = "test-token-0123456789abcdef";
    private const string TestAuthor = "urn:li:person:abcdefghij";

    private static Func<string, string?> Env(params (string Name, string Value)[] values)
        => name => values.Where(v => v.Name == name).Select(v => v.Value).FirstOrDefault();

    private static (string, string)[] Enabled(params (string, string)[] extra)
        => [("LARI_TEST_LIVE_LINKEDIN", "1"), ("LARI_TEST_LIVE_LINKEDIN_API_KEY", TestToken), ("LARI_TEST_LIVE_LINKEDIN_AUTHOR_URN", TestAuthor), .. extra];

    [Fact]
    public async Task TheDryRunPassesEveryScenarioOverTheFakeAndDeletesEveryPost()
    {
        var run = LinkedInLiveRun.Create(Env(("LARI_TEST_LIVE_LINKEDIN_DRYRUN", "1")));

        await run.Suite.RunAsync("dry 1", 0m, s => run.Scenarios.PostReadDeleteAsync(s, LinkedInSteps.PostReadDelete));
        await run.Suite.RunAsync("dry 2", 0m, s => run.Scenarios.SameKeyTwiceAsync(s, LinkedInSteps.SameKeyTwice));
        await run.Suite.RunAsync("dry 3", 0m, s => run.Scenarios.DifferentKeysSameTextAsync(s, LinkedInSteps.DifferentKeysSameText));
        await run.Suite.RunAsync("dry 4", 0m, s => run.Scenarios.RejectsABadTokenAsync(s, LinkedInSteps.BadToken));

        Assert.Equal(0, run.Fake!.LivePosts);
        Assert.All(run.Fake.Handler.Requests, r => Assert.EndsWith(LiveSuite.FakeHostSuffix, r.Uri!.Host));
        Assert.Equal(run.Fake.Handler.Requests.Count, run.Suite.RequestCount);
        Assert.All(run.Fake.Handler.Requests.Where(r => r.Method == HttpMethod.Post), r => Assert.NotNull(r.Header("X-Lari-Idempotency-Key")));
        Assert.Contains(run.Report.Lines, l => l.Contains("linkedin_version_header_sent") && l.Contains("202401"));
        Assert.Contains(run.Report.Lines, l => l.Contains("same_key_second_publish") && l.Contains("rejected"));
    }

    [Fact]
    public async Task WithoutTheConfirmationNothingIsBuiltOrSent()
    {
        var run = LinkedInLiveRun.Create(Env(Enabled()));

        Assert.False(LivePublicPost.Allowed(run.Suite));
        Assert.Equal("LARI_TEST_LIVE_LINKEDIN_ALLOW_PUBLIC_POST", LivePublicPost.Variable(run.Suite));
        Assert.False(LivePublicPost.Allowed(LinkedInLiveRun.Create(Env(Enabled(("LARI_TEST_LIVE_LINKEDIN_ALLOW_PUBLIC_POST", "true")))).Suite));
        Assert.True(LivePublicPost.Allowed(LinkedInLiveRun.Create(Env(Enabled(("LARI_TEST_LIVE_LINKEDIN_ALLOW_PUBLIC_POST", "1")))).Suite));
        var s = new LiveScenario(run.Suite, CancellationToken.None);
        await Assert.ThrowsAsync<InvalidOperationException>(() => run.Scenarios.PostReadDeleteAsync(s, LinkedInSteps.PostReadDelete));
        await Assert.ThrowsAsync<InvalidOperationException>(() => run.Scenarios.SameKeyTwiceAsync(s, LinkedInSteps.SameKeyTwice));
        await Assert.ThrowsAsync<InvalidOperationException>(() => run.Scenarios.DifferentKeysSameTextAsync(s, LinkedInSteps.DifferentKeysSameText));

        Assert.Equal(0, run.Suite.RequestCount);
        Assert.Equal(0, run.Budget.Requests);
    }

    [Fact]
    public void WithoutTheSwitchTheTokenOrTheAuthorEveryScenarioIsSkippedWithAReasonThatNamesTheVariable()
    {
        var off = LinkedInLiveRun.Create(Env()).Suite;
        var noKey = LinkedInLiveRun.Create(Env(("LARI_TEST_LIVE_LINKEDIN", "1"))).Suite;
        var noAuthor = LinkedInLiveRun.Create(Env(("LARI_TEST_LIVE_LINKEDIN", "1"), ("LARI_TEST_LIVE_LINKEDIN_API_KEY", TestToken))).Suite;

        Assert.Contains("LARI_TEST_LIVE_LINKEDIN=1", off.Gate("bad-token", 0m, "AUTHOR_URN").SkipReason);
        Assert.Contains("LARI_TEST_LIVE_LINKEDIN_API_KEY", noKey.Gate("bad-token", 0m, "AUTHOR_URN").SkipReason);
        Assert.Contains("LARI_TEST_LIVE_LINKEDIN_AUTHOR_URN", noAuthor.Gate("bad-token", 0m, "AUTHOR_URN").SkipReason);
        Assert.DoesNotContain(TestToken, noAuthor.Gate("bad-token", 0m, "AUTHOR_URN").SkipReason);
    }

    [Fact]
    public void StepsAreSelectableAndATypoFailsLoudly()
    {
        var readOnly = LinkedInLiveRun.Create(Env(Enabled(("LARI_TEST_LIVE_LINKEDIN_STEPS", "readonly")))).Suite;

        Assert.True(readOnly.Gate("bad-token", 0m).CanRun);
        Assert.False(readOnly.Gate("same-key-twice", 0m).CanRun);
        Assert.Throws<InvalidOperationException>(() => LinkedInLiveRun.Create(Env(Enabled(("LARI_TEST_LIVE_LINKEDIN_STEPS", "post-delete")))));
    }

    [Fact]
    public void TheActionBudgetStopsBeforeAScenarioThatWouldPassTheCap()
    {
        var run = LinkedInLiveRun.Create(Env(("LARI_TEST_LIVE_LINKEDIN_DRYRUN", "1"), ("LARI_TEST_LIVE_LINKEDIN_MAX_ACTIONS", "3")));

        run.Budget.Reserve("first", 3);
        var stop = Assert.Throws<LiveStopException>(() => run.Budget.Reserve("second", 1));

        Assert.Contains("LARI_TEST_LIVE_LINKEDIN_MAX_ACTIONS", stop.Message);
        Assert.Empty(run.Fake!.Handler.Requests);
    }

    [Fact]
    public async Task ARealHostRequestedThroughTheContainerIsRefusedAndTheAuthorIsRedacted()
    {
        var run = LinkedInLiveRun.Create(Env(("LARI_TEST_LIVE_LINKEDIN_DRYRUN", "1"), ("LARI_TEST_LIVE_LINKEDIN_AUTHOR_URN", TestAuthor)));
        using var clients = run.Build(null);
        using var http = clients.Provider.GetRequiredService<IHttpClientFactory>().CreateClient("probe");

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(
            () => http.GetAsync("https://api.linkedin.com/v2/ugcPosts/x", TestContext.Current.CancellationToken));

        Assert.Contains("only hosts ending in '.invalid'", refused.Message);
        Assert.Empty(run.Fake!.Handler.Requests);
        Assert.DoesNotContain(TestAuthor, run.Suite.Redact($"author {TestAuthor} token {TestToken}"));
    }
}
