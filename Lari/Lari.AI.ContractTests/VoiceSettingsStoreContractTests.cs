using Lari.AI.Core.Voice.Domain;
using Lari.AI.Core.Voice.Ports;
using Xunit;

namespace Lari.AI.ContractTests;

/// <summary>What every <see cref="IVoiceSettingsStore"/> must do.</summary>
public abstract class VoiceSettingsStoreContractTests : IAsyncLifetime
{
    private IVoiceSettingsStore? _store;

    protected abstract Task<IVoiceSettingsStore?> CreateStoreAsync();

    protected virtual ValueTask DisposeStoreAsync() => ValueTask.CompletedTask;

    public async ValueTask InitializeAsync() => _store = await CreateStoreAsync();

    public ValueTask DisposeAsync() => DisposeStoreAsync();

    private IVoiceSettingsStore Store
    {
        get
        {
            Assert.SkipWhen(_store is null, "The store's server is not available.");
            return _store!;
        }
    }

    [Fact]
    public async Task NothingSavedReadsAsNull()
    {
        var token = TestContext.Current.CancellationToken;

        Assert.Null(await Store.GetPreferencesAsync("a", "u", token));
        Assert.Null(await Store.GetLimitsAsync("a", token));
        Assert.Null(await Store.GetEnginesAsync("a", token));
    }

    [Fact]
    public async Task PreferencesBelongToOneUserOfOneTenantAndASaveReplaces()
    {
        var token = TestContext.Current.CancellationToken;
        var first = new VoicePreferences { Language = null, VoiceId = "pm_alex", Speed = 1.2, ReadRepliesAloud = true, SendWithoutReview = true };

        await Store.SavePreferencesAsync("a", "u", first, token);
        await Store.SavePreferencesAsync("b", "u", new VoicePreferences { ReplyWithAudioOnChannels = true }, token);

        Assert.Equal(first, await Store.GetPreferencesAsync("a", "u", token));
        Assert.True((await Store.GetPreferencesAsync("b", "u", token))!.ReplyWithAudioOnChannels);
        Assert.Null(await Store.GetPreferencesAsync("a", "other", token));

        await Store.SavePreferencesAsync("a", "u", first with { Speed = 0.8 }, token);
        Assert.Equal(0.8, (await Store.GetPreferencesAsync("a", "u", token))!.Speed);
    }

    [Fact]
    public async Task LimitsAndEnginesBelongToOneTenantAndASaveReplaces()
    {
        var token = TestContext.Current.CancellationToken;
        var limits = new VoiceLimitsOptions { MaxMessageSeconds = 30, AudioRetentionDays = 0, DailyMinutesPerUser = 0, StoreConversationAudio = true };
        var engines = new VoiceEngineOptions { TranscriptionModule = "one", SpeechModule = "two" };

        await Store.SaveLimitsAsync("a", new VoiceLimitsOptions(), token);
        await Store.SaveLimitsAsync("a", limits, token);
        await Store.SaveEnginesAsync("a", engines, token);

        Assert.Equal(limits, await Store.GetLimitsAsync("a", token));
        Assert.Equal(engines, await Store.GetEnginesAsync("a", token));
        Assert.Null(await Store.GetLimitsAsync("b", token));
        Assert.Null(await Store.GetEnginesAsync("b", token));
    }
}
