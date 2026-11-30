using Lari.AI.LiveSuites;
using Xunit;

namespace Lari.AI.Channels.WhatsApp.Tests.Live;

/// <summary>
/// Opt-in live contract suite against a WhatsApp Business test number. Without
/// <c>LARI_TEST_LIVE_WHATSAPP=1</c>, <c>LARI_TEST_LIVE_WHATSAPP_API_KEY</c> (an access token of the test account) and
/// <c>LARI_TEST_LIVE_WHATSAPP_PHONE_NUMBER_ID</c> every test is skipped, never failed. The two sending tests also need
/// <c>LARI_TEST_LIVE_WHATSAPP_TO</c> (a recipient number you own and added to the test number's allowed recipients) and
/// <c>LARI_TEST_LIVE_WHATSAPP_ALLOW_SEND=1</c>; messages carry the text <c>l4ri live contract check</c> or an approved template.
/// Other variables: <c>_TEMPLATE</c> (default <c>hello_world</c>) and <c>_TEMPLATE_LANGUAGE</c> (default <c>en_US</c>),
/// <c>_MEDIA_ID</c> (a media id you sent from the phone; required by the media step), <c>_MAX_MEDIA_BYTES</c> (default 5 MiB),
/// <c>_API_VERSION</c> (default <c>v23.0</c>), <c>_STEPS</c> (<c>template-send</c>, <c>text-send</c>, <c>media-resolve</c>,
/// <c>bad-token</c>, <c>all</c>, <c>readonly</c>), <c>_MAX_ACTIONS</c> (default 6), <c>_MAX_SECONDS</c>, <c>_REPORT_FILE</c>,
/// <c>_BASE_URL</c> (https only). The webhook path is a manual procedure. <c>LARI_TEST_LIVE_WHATSAPP_DRYRUN=1</c> runs against a
/// local fake on a <c>.invalid</c> host. See docs/operations/live-provider-tests.md.
/// </summary>
public sealed class WhatsAppLiveContractTests
{
    [Fact]
    public async Task SendsAnApprovedTemplate()
    {
        var run = WhatsAppLiveRun.Begin(WhatsAppSteps.TemplateSend, "TO");
        LiveSend.SkipUnlessAllowed(run.Suite);
        await run.Budget.RunAsync("1 SendsAnApprovedTemplate", 1, run.SendsATemplateAsync);
    }

    [Fact]
    public async Task SendsATextInsideTheServiceWindow()
    {
        var run = WhatsAppLiveRun.Begin(WhatsAppSteps.TextSend, "TO");
        LiveSend.SkipUnlessAllowed(run.Suite);
        await run.Budget.RunAsync("2 SendsATextInsideTheServiceWindow", 1, run.SendsATextAsync);
    }

    [Fact]
    public async Task ResolvesAndDownloadsMedia()
    {
        var run = WhatsAppLiveRun.Begin(WhatsAppSteps.MediaResolve, "MEDIA_ID");
        await run.Budget.RunAsync("3 ResolvesAndDownloadsMedia", 2, run.ResolvesAndDownloadsMediaAsync);
    }

    [Fact]
    public async Task RejectsABadToken()
    {
        var run = WhatsAppLiveRun.Begin(WhatsAppSteps.BadToken, "TO");
        await run.Budget.RunAsync("4 RejectsABadToken", 1, run.RejectsABadTokenAsync);
    }
}
