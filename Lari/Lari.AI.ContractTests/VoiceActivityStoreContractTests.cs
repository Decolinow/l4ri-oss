using Lari.AI.Core.Voice.Ports;
using Xunit;

namespace Lari.AI.ContractTests;

/// <summary>What every <see cref="IVoiceActivityStore"/> must do.</summary>
public abstract class VoiceActivityStoreContractTests : IAsyncLifetime
{
    private static readonly DateOnly Day = DateOnly.FromDateTime(DateTime.UtcNow);
    private IVoiceActivityStore? _store;

    protected abstract Task<IVoiceActivityStore?> CreateStoreAsync();

    protected virtual ValueTask DisposeStoreAsync() => ValueTask.CompletedTask;

    public async ValueTask InitializeAsync() => _store = await CreateStoreAsync();

    public ValueTask DisposeAsync() => DisposeStoreAsync();

    private IVoiceActivityStore Store
    {
        get
        {
            Assert.SkipWhen(_store is null, "The store's server is not available.");
            return _store!;
        }
    }

    [Fact]
    public async Task ConsentBelongsToOneUserAndASaveReplaces()
    {
        var token = TestContext.Current.CancellationToken;
        var accepted = new VoiceConsent("2", new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero));

        Assert.Null(await Store.GetConsentAsync("a", "u", token));
        await Store.SaveConsentAsync("a", "u", accepted with { Version = "1" }, token);
        await Store.SaveConsentAsync("a", "u", accepted, token);

        Assert.Equal(accepted, await Store.GetConsentAsync("a", "u", token));
        Assert.Null(await Store.GetConsentAsync("b", "u", token));
    }

    [Fact]
    public async Task SecondsAreAddedOnlyWithinTheLimitOfTheDay()
    {
        var token = TestContext.Current.CancellationToken;

        Assert.False(await Store.TryAddSecondsAsync("a", "u", Day, 61, 60, token));
        Assert.True(await Store.TryAddSecondsAsync("a", "u", Day, 40, 60, token));
        Assert.False(await Store.TryAddSecondsAsync("a", "u", Day, 21, 60, token));
        Assert.True(await Store.TryAddSecondsAsync("a", "u", Day, 20, 60, token));
        Assert.True(await Store.TryAddSecondsAsync("a", "u", Day.AddDays(1), 60, 60, token));
        Assert.Equal(60, await Store.GetSecondsAsync("a", "u", Day, token));

        await Store.RemoveSecondsAsync("a", "u", Day, 20, token);
        Assert.Equal(40, await Store.GetSecondsAsync("a", "u", Day, token));
        Assert.Equal(0, await Store.GetSecondsAsync("b", "u", Day, token));
    }

    [Fact]
    public async Task ParallelAddsNeverPassTheLimit()
    {
        var token = TestContext.Current.CancellationToken;

        var added = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Store.TryAddSecondsAsync("a", "p", Day, 10, 50, token)));

        Assert.True(added.Count(result => result) <= 5);
        Assert.Equal(added.Count(result => result) * 10, await Store.GetSecondsAsync("a", "p", Day, token));
    }
}
