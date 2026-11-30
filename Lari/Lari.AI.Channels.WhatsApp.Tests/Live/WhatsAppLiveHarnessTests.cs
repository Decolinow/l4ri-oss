using Lari.AI.LiveSuites;
using Lari.AI.Testing.Http;
using Xunit;

namespace Lari.AI.Channels.WhatsApp.Tests.Live;

/// <summary>
/// Offline tests of the WhatsApp live suite itself. They always run (no token, no network, no process environment): the dry run
/// executes every scenario against the fake Cloud API, and the guards (gate, steps, action budget, send confirmation, host
/// refusal, redaction of the recipient and the phone number id) are checked directly.
/// </summary>
public sealed class WhatsAppLiveHarnessTests
{
    private const string TestToken = "test-token-0123456789abcdef";
    private const string TestTo = "15559876543";
    private const string TestPhoneId = "109876543210987";

    private static Func<string, string?> Env(params (string Name, string Value)[] values)
        => name => values.Where(v => v.Name == name).Select(v => v.Value).FirstOrDefault();

    private static (string, string)[] Enabled(params (string, string)[] extra)
        => [("LARI_TEST_LIVE_WHATSAPP", "1"), ("LARI_TEST_LIVE_WHATSAPP_API_KEY", TestToken), ("LARI_TEST_LIVE_WHATSAPP_PHONE_NUMBER_ID", TestPhoneId), .. extra];

    [Fact]
    public async Task TheDryRunPassesEveryScenarioOverTheFakeAndRecordsThePolicyError()
    {
        var run = WhatsAppLiveRun.Create(Env(("LARI_TEST_LIVE_WHATSAPP_DRYRUN", "1")));

        await run.Suite.RunAsync("dry 1", 0m, run.SendsATemplateAsync);
        await run.Suite.RunAsync("dry 2", 0m, run.SendsATextAsync);
        await run.Suite.RunAsync("dry 3", 0m, run.ResolvesAndDownloadsMediaAsync);
        await run.Suite.RunAsync("dry 4", 0m, run.RejectsABadTokenAsync);

        Assert.Equal(1, run.Fake!.Accepted);
        Assert.All(run.Fake.Handler.Requests, r => Assert.EndsWith(LiveSuite.FakeHostSuffix, r.Uri!.Host));
        Assert.Equal(run.Fake.Handler.Requests.Count, run.Suite.RequestCount);
        Assert.Contains(run.Report.Lines, l => l.Contains("text_send_policy_error") && l.Contains("meta_code=131047"));
        Assert.Contains(run.Report.Lines, l => l.Contains("cdn_host") && l.Contains("media.invalid"));
        Assert.Contains(run.Report.Lines, l => l.Contains("bad_token_send") && l.Contains("meta_code=190"));
    }

    [Fact]
    public async Task ATextInsideAnOpenServiceWindowIsAccepted()
    {
        var run = WhatsAppLiveRun.Create(Env(("LARI_TEST_LIVE_WHATSAPP_DRYRUN", "1")));
        run.Fake!.ServiceWindowOpen = true;

        await run.Suite.RunAsync("dry", 0m, run.SendsATextAsync);

        Assert.Equal(1, run.Fake.Accepted);
        Assert.Contains(run.Report.Lines, l => l.Contains("accepted inside the service window"));
    }

    [Fact]
    public async Task WithoutTheConfirmationNothingIsBuiltOrSent()
    {
        var run = WhatsAppLiveRun.Create(Env(Enabled(("LARI_TEST_LIVE_WHATSAPP_TO", TestTo))));

        Assert.False(LiveSend.Allowed(run.Suite));
        Assert.Equal("LARI_TEST_LIVE_WHATSAPP_ALLOW_SEND", LiveSend.Variable(run.Suite));
        Assert.False(LiveSend.Allowed(WhatsAppLiveRun.Create(Env(Enabled(("LARI_TEST_LIVE_WHATSAPP_ALLOW_SEND", "true")))).Suite));
        Assert.True(LiveSend.Allowed(WhatsAppLiveRun.Create(Env(Enabled(("LARI_TEST_LIVE_WHATSAPP_ALLOW_SEND", "1")))).Suite));
        var s = new LiveScenario(run.Suite, CancellationToken.None);
        await Assert.ThrowsAsync<InvalidOperationException>(() => run.SendsATemplateAsync(s));
        await Assert.ThrowsAsync<InvalidOperationException>(() => run.SendsATextAsync(s));

        Assert.Equal(0, run.Suite.RequestCount);
        Assert.Equal(0, run.Budget.Requests);
    }

    [Fact]
    public void WithoutTheSwitchTheTokenOrTheNumberEveryScenarioIsSkippedWithAReasonThatNamesTheVariable()
    {
        var off = WhatsAppLiveRun.Create(Env()).Suite;
        var noKey = WhatsAppLiveRun.Create(Env(("LARI_TEST_LIVE_WHATSAPP", "1"))).Suite;
        var noPhone = WhatsAppLiveRun.Create(Env(("LARI_TEST_LIVE_WHATSAPP", "1"), ("LARI_TEST_LIVE_WHATSAPP_API_KEY", TestToken))).Suite;
        var noTo = WhatsAppLiveRun.Create(Env(Enabled())).Suite;

        Assert.Contains("LARI_TEST_LIVE_WHATSAPP=1", off.Gate("bad-token", 0m, "PHONE_NUMBER_ID").SkipReason);
        Assert.Contains("LARI_TEST_LIVE_WHATSAPP_API_KEY", noKey.Gate("bad-token", 0m, "PHONE_NUMBER_ID").SkipReason);
        Assert.Contains("LARI_TEST_LIVE_WHATSAPP_PHONE_NUMBER_ID", noPhone.Gate("bad-token", 0m, "PHONE_NUMBER_ID").SkipReason);
        Assert.Contains("LARI_TEST_LIVE_WHATSAPP_TO", noTo.Gate("template-send", 0m, "PHONE_NUMBER_ID", "TO").SkipReason);
        Assert.DoesNotContain(TestToken, noPhone.Gate("bad-token", 0m, "PHONE_NUMBER_ID").SkipReason);
    }

    [Fact]
    public void StepsAreSelectableAndATypoFailsLoudly()
    {
        var readOnly = WhatsAppLiveRun.Create(Env(Enabled(("LARI_TEST_LIVE_WHATSAPP_STEPS", "readonly")))).Suite;

        Assert.True(readOnly.Gate("media-resolve", 0m).CanRun);
        Assert.True(readOnly.Gate("bad-token", 0m).CanRun);
        Assert.False(readOnly.Gate("template-send", 0m).CanRun);
        Assert.Throws<InvalidOperationException>(() => WhatsAppLiveRun.Create(Env(Enabled(("LARI_TEST_LIVE_WHATSAPP_STEPS", "template")))));
    }

    [Fact]
    public void TheActionBudgetStopsBeforeAScenarioThatWouldPassTheCap()
    {
        var run = WhatsAppLiveRun.Create(Env(("LARI_TEST_LIVE_WHATSAPP_DRYRUN", "1"), ("LARI_TEST_LIVE_WHATSAPP_MAX_ACTIONS", "2")));

        run.Budget.Reserve("first", 2);
        var stop = Assert.Throws<LiveStopException>(() => run.Budget.Reserve("second", 1));

        Assert.Contains("LARI_TEST_LIVE_WHATSAPP_MAX_ACTIONS", stop.Message);
        Assert.Empty(run.Fake!.Handler.Requests);
    }

    [Fact]
    public async Task ARealHostIsRefusedInTheDryRunAndTheRecipientAndPhoneIdAreRedacted()
    {
        var run = WhatsAppLiveRun.Create(Env(("LARI_TEST_LIVE_WHATSAPP_DRYRUN", "1"), ("LARI_TEST_LIVE_WHATSAPP_TO", TestTo), ("LARI_TEST_LIVE_WHATSAPP_PHONE_NUMBER_ID", TestPhoneId)));
        using var clients = run.Build();

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(
            () => clients.Http.GetAsync("https://graph.facebook.com/v23.0/x", TestContext.Current.CancellationToken));

        Assert.Contains("only hosts ending in '.invalid'", refused.Message);
        Assert.Empty(run.Fake!.Handler.Requests);
        var text = run.Suite.Redact($"to {TestTo} phone {TestPhoneId}");
        Assert.DoesNotContain(TestTo, text);
        Assert.DoesNotContain(TestPhoneId, text);
    }
}
