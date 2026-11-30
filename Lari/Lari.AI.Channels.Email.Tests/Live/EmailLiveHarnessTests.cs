using Lari.AI.LiveSuites;
using Lari.AI.Testing.Http;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Channels.Email.Tests.Live;

/// <summary>
/// Offline tests of the Email live suite itself. They always run (no key, no network, no process environment): the dry run
/// executes every scenario against the fake SendGrid API, and the guards (gate, steps, action budget, send confirmation, the cap
/// on real mails, host refusal through the dependency injection container, redaction of the addresses) are checked directly.
/// </summary>
public sealed class EmailLiveHarnessTests
{
    private const string TestKey = "test-key-0123456789abcdef";
    private const string TestFrom = "verified@example.com";
    private const string TestTo = "mailbox@example.net";

    private static Func<string, string?> Env(params (string Name, string Value)[] values)
        => name => values.Where(v => v.Name == name).Select(v => v.Value).FirstOrDefault();

    private static (string, string)[] Enabled(params (string, string)[] extra)
        => [("LARI_TEST_LIVE_EMAIL", "1"), ("LARI_TEST_LIVE_EMAIL_API_KEY", TestKey), ("LARI_TEST_LIVE_EMAIL_FROM", TestFrom), ("LARI_TEST_LIVE_EMAIL_TO", TestTo), .. extra];

    [Fact]
    public async Task TheDryRunPassesEveryScenarioAndSendsExactlyThreeMails()
    {
        var run = EmailLiveRun.Create(Env(("LARI_TEST_LIVE_EMAIL_DRYRUN", "1")));

        await run.Suite.RunAsync("dry 1", 0m, run.SendsOnePlainTextMailAsync);
        await run.Suite.RunAsync("dry 2", 0m, run.SameKeyTwiceAsync);
        await run.Suite.RunAsync("dry 3", 0m, run.RejectsAnUnverifiedSenderAsync);
        await run.Suite.RunAsync("dry 4", 0m, run.RejectsABadKeyAsync);

        Assert.Equal(3, run.Fake!.Accepted);
        Assert.Equal(3, run.Mails.Accepted);
        Assert.All(run.Fake.Handler.Requests, r => Assert.EndsWith(LiveSuite.FakeHostSuffix, r.Uri!.Host));
        Assert.Equal(run.Fake.Handler.Requests.Count, run.Suite.RequestCount);
        Assert.All(run.Fake.Handler.Requests, r => Assert.NotNull(r.Header("X-Idempotency-Key")));
        Assert.Contains(run.Report.Lines, l => l.Contains("real_mails_accepted") && l.Contains("3 of 3"));
        Assert.Contains(run.Report.Lines, l => l.Contains("unverified_sender_send") && l.Contains("code=403"));
        Assert.Contains(run.Report.Lines, l => l.Contains("bad_key_send") && l.Contains("code=401"));
    }

    [Fact]
    public async Task AFourthMailIsRefusedBeforeItLeavesTheProcess()
    {
        var run = EmailLiveRun.Create(Env(("LARI_TEST_LIVE_EMAIL_DRYRUN", "1")));

        await run.Suite.RunAsync("dry 1", 0m, run.SendsOnePlainTextMailAsync);
        await run.Suite.RunAsync("dry 2", 0m, run.SameKeyTwiceAsync);
        var sent = run.Fake!.Handler.Requests.Count;
        var refused = await Assert.ThrowsAsync<LiveScenarioException>(() => run.Suite.RunAsync("dry 3", 0m, run.SendsOnePlainTextMailAsync));

        Assert.Contains("limit of 3 real message", refused.Message);
        Assert.Equal(sent, run.Fake.Handler.Requests.Count);
        Assert.Equal(3, run.Fake.Accepted);
    }

    [Fact]
    public async Task WithoutTheConfirmationNothingIsBuiltOrSent()
    {
        var run = EmailLiveRun.Create(Env(Enabled()));

        Assert.False(LiveSend.Allowed(run.Suite));
        Assert.Equal("LARI_TEST_LIVE_EMAIL_ALLOW_SEND", LiveSend.Variable(run.Suite));
        Assert.False(LiveSend.Allowed(EmailLiveRun.Create(Env(Enabled(("LARI_TEST_LIVE_EMAIL_ALLOW_SEND", "true")))).Suite));
        Assert.True(LiveSend.Allowed(EmailLiveRun.Create(Env(Enabled(("LARI_TEST_LIVE_EMAIL_ALLOW_SEND", "1")))).Suite));
        var s = new LiveScenario(run.Suite, CancellationToken.None);
        await Assert.ThrowsAsync<InvalidOperationException>(() => run.SendsOnePlainTextMailAsync(s));
        await Assert.ThrowsAsync<InvalidOperationException>(() => run.SameKeyTwiceAsync(s));
        await Assert.ThrowsAsync<InvalidOperationException>(() => run.RejectsAnUnverifiedSenderAsync(s));

        Assert.Equal(0, run.Suite.RequestCount);
        Assert.Equal(0, run.Budget.Requests);
        Assert.Equal(0, run.Mails.Accepted);
    }

    [Fact]
    public void WithoutTheSwitchTheKeyOrTheAddressesEveryScenarioIsSkippedWithAReasonThatNamesTheVariable()
    {
        var off = EmailLiveRun.Create(Env()).Suite;
        var noKey = EmailLiveRun.Create(Env(("LARI_TEST_LIVE_EMAIL", "1"))).Suite;
        var noFrom = EmailLiveRun.Create(Env(("LARI_TEST_LIVE_EMAIL", "1"), ("LARI_TEST_LIVE_EMAIL_API_KEY", TestKey))).Suite;

        Assert.Contains("LARI_TEST_LIVE_EMAIL=1", off.Gate("bad-key", 0m, "FROM", "TO").SkipReason);
        Assert.Contains("LARI_TEST_LIVE_EMAIL_API_KEY", noKey.Gate("bad-key", 0m, "FROM", "TO").SkipReason);
        Assert.Contains("LARI_TEST_LIVE_EMAIL_FROM", noFrom.Gate("bad-key", 0m, "FROM", "TO").SkipReason);
        Assert.DoesNotContain(TestKey, noFrom.Gate("bad-key", 0m, "FROM", "TO").SkipReason);
    }

    [Fact]
    public void StepsAreSelectableAndATypoFailsLoudly()
    {
        var readOnly = EmailLiveRun.Create(Env(Enabled(("LARI_TEST_LIVE_EMAIL_STEPS", "readonly")))).Suite;

        Assert.True(readOnly.Gate("bad-key", 0m).CanRun);
        Assert.False(readOnly.Gate("send-one", 0m).CanRun);
        Assert.False(readOnly.Gate("unverified-sender", 0m).CanRun);
        Assert.Throws<InvalidOperationException>(() => EmailLiveRun.Create(Env(Enabled(("LARI_TEST_LIVE_EMAIL_STEPS", "send")))));
    }

    [Fact]
    public void TheActionBudgetAndTheMailCapAreConfigurable()
    {
        var run = EmailLiveRun.Create(Env(("LARI_TEST_LIVE_EMAIL_DRYRUN", "1"), ("LARI_TEST_LIVE_EMAIL_MAX_ACTIONS", "2"), ("LARI_TEST_LIVE_EMAIL_MAX_MAILS", "1")));

        run.Budget.Reserve("first", 2);
        var stop = Assert.Throws<LiveStopException>(() => run.Budget.Reserve("second", 1));

        Assert.Contains("LARI_TEST_LIVE_EMAIL_MAX_ACTIONS", stop.Message);
        Assert.Equal(1, run.Mails.Max);
        Assert.Equal(3, EmailLiveRun.Create(Env()).Mails.Max);
        Assert.Empty(run.Fake!.Handler.Requests);
    }

    [Fact]
    public async Task ARealHostRequestedThroughTheContainerIsRefusedAndTheAddressesAreRedacted()
    {
        var run = EmailLiveRun.Create(Env(("LARI_TEST_LIVE_EMAIL_DRYRUN", "1"), ("LARI_TEST_LIVE_EMAIL_FROM", TestFrom), ("LARI_TEST_LIVE_EMAIL_TO", TestTo)));
        using var clients = run.Build();
        using var http = clients.Provider.GetRequiredService<IHttpClientFactory>().CreateClient("probe");

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(
            () => http.GetAsync("https://api.sendgrid.com/v3/mail/send", TestContext.Current.CancellationToken));

        Assert.Contains("only hosts ending in '.invalid'", refused.Message);
        Assert.Empty(run.Fake!.Handler.Requests);
        var text = run.Suite.Redact($"from {TestFrom} to {TestTo}");
        Assert.DoesNotContain(TestFrom, text);
        Assert.DoesNotContain(TestTo, text);
    }
}
