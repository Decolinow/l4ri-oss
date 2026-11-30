using Lari.AI.LiveSuites;
using Xunit;

namespace Lari.AI.Channels.Email.Tests.Live;

/// <summary>
/// Opt-in live contract suite against SendGrid with a test mailbox. Without <c>LARI_TEST_LIVE_EMAIL=1</c>,
/// <c>LARI_TEST_LIVE_EMAIL_API_KEY</c> (a key limited to Mail Send), <c>LARI_TEST_LIVE_EMAIL_FROM</c> (a verified sender) and
/// <c>LARI_TEST_LIVE_EMAIL_TO</c> (a mailbox you own) every test is skipped, never failed. The adapter does not use SendGrid's
/// sandbox mode, so the three tests that could send real mail (<c>unverified-sender</c> is expected to be refused) also need <c>LARI_TEST_LIVE_EMAIL_ALLOW_SEND=1</c>; a run accepts at
/// most three real mails (<c>_MAX_MAILS</c>, default 3: one for <c>send-one</c>, two for <c>same-key-twice</c>) and states the count
/// in the result line. Other variables: <c>_STEPS</c> (<c>send-one</c>, <c>same-key-twice</c>, <c>unverified-sender</c>,
/// <c>bad-key</c>, <c>all</c>, <c>readonly</c>), <c>_MAX_ACTIONS</c> (default 6), <c>_MAX_SECONDS</c>, <c>_REPORT_FILE</c>,
/// <c>_BASE_URL</c> (https only). <c>LARI_TEST_LIVE_EMAIL_DRYRUN=1</c> runs against a local fake on a <c>.invalid</c> host. See
/// docs/operations/live-provider-tests.md.
/// </summary>
public sealed class EmailLiveContractTests
{
    [Fact]
    public async Task SendsOnePlainTextMail()
    {
        var run = EmailLiveRun.Begin(EmailSteps.SendOne);
        LiveSend.SkipUnlessAllowed(run.Suite);
        await run.Budget.RunAsync("1 SendsOnePlainTextMail", 1, run.SendsOnePlainTextMailAsync);
    }

    [Fact]
    public async Task SameKeyTwiceIsRecorded()
    {
        var run = EmailLiveRun.Begin(EmailSteps.SameKeyTwice);
        LiveSend.SkipUnlessAllowed(run.Suite);
        await run.Budget.RunAsync("2 SameKeyTwiceIsRecorded", 2, run.SameKeyTwiceAsync);
    }

    [Fact]
    public async Task RejectsAnUnverifiedSender()
    {
        var run = EmailLiveRun.Begin(EmailSteps.UnverifiedSender);
        LiveSend.SkipUnlessAllowed(run.Suite);
        await run.Budget.RunAsync("3 RejectsAnUnverifiedSender", 1, run.RejectsAnUnverifiedSenderAsync);
    }

    [Fact]
    public async Task RejectsABadKey()
    {
        var run = EmailLiveRun.Begin(EmailSteps.BadKey);
        await run.Budget.RunAsync("4 RejectsABadKey", 1, run.RejectsABadKeyAsync);
    }
}
