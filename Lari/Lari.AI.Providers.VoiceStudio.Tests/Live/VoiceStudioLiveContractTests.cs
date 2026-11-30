using Xunit;

namespace Lari.AI.Providers.VoiceStudio.Tests.Live;

/// <summary>
/// Opt-in contract test against the operator's own VoiceStudio service. Skipped unless
/// <c>LARI_TEST_LIVE_VOICESTUDIO=1</c>; no network call is made otherwise. Other variables:
/// <c>LARI_TEST_LIVE_VOICESTUDIO_BASE_URL</c> (default <c>http://localhost:3900</c>),
/// <c>LARI_TEST_LIVE_VOICESTUDIO_API_KEY</c> (optional), <c>LARI_TEST_LIVE_VOICESTUDIO_MAX_SECONDS</c> (default 60),
/// <c>LARI_TEST_LIVE_VOICESTUDIO_PROFILE_ID</c> (a saved profile, for synthesis and reference audio),
/// <c>LARI_TEST_LIVE_VOICESTUDIO_MODEL_ID</c> (optional engine id) and, for cloning, both
/// <c>LARI_TEST_LIVE_VOICESTUDIO_REFERENCE_FILE</c> (a recording the operator may use) and
/// <c>LARI_TEST_LIVE_VOICESTUDIO_ALLOW_CLONE=1</c>. The service is local, so there is no cost cap. The scenarios are
/// shared with the offline dry run in <see cref="VoiceStudioLiveHarnessTests"/>.
/// </summary>
public sealed class VoiceStudioLiveContractTests
{
    private static VoiceStudioLiveRun Run()
    {
        var run = new VoiceStudioLiveRun(
            Environment.GetEnvironmentVariable,
            new PlainHttpClientFactory(new SocketsHttpHandler { AllowAutoRedirect = false }));
        Assert.SkipWhen(run.SkipReason is not null, run.SkipReason ?? string.Empty);
        return run;
    }

    [Fact]
    public async Task ListsProfiles()
        => await VoiceStudioLiveScenarios.ListsProfiles(Run(), TestContext.Current.CancellationToken);

    [Fact]
    public async Task SynthesizesAShortPhraseWithAnExistingProfile()
    {
        var run = Run();
        Assert.SkipWhen(run.ProfileId is null, $"Set {VoiceStudioLiveVariables.ProfileId} to a saved profile id.");
        await VoiceStudioLiveScenarios.SynthesizesAShortPhraseWithAnExistingProfile(run, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task ReadsReferenceAudio()
    {
        var run = Run();
        Assert.SkipWhen(run.ProfileId is null, $"Set {VoiceStudioLiveVariables.ProfileId} to a saved profile id.");
        await VoiceStudioLiveScenarios.ReadsReferenceAudio(run, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task ClonesAndLeavesOneRecord()
    {
        var run = Run();
        Assert.SkipWhen(
            !run.CloneAllowed || run.ReferenceFile is null || !File.Exists(run.ReferenceFile),
            $"Cloning is opt-in twice: set {VoiceStudioLiveVariables.ReferenceFile} to a recording you may use and {VoiceStudioLiveVariables.AllowClone}=1. The profile 'l4ri-live-<guid>' stays in VoiceStudio until you delete it.");
        await VoiceStudioLiveScenarios.ClonesAndLeavesOneRecord(run, TestContext.Current.CancellationToken);
    }
}
