using Lari.AI.Core.Home.Domain;
using Lari.AI.Core.Home.Ports;
using Lari.AI.Core.Secrets.Domain;
using Xunit;

namespace Lari.AI.ContractTests;

/// <summary>The four stores of the home under test.</summary>
public sealed record HomeStores(IHomeConnectionStore Connections, IHomeEntityGrantStore Grants, IHomeLimitsStore Limits, IHomeAuditStore Audit);

/// <summary>What every set of home stores must do.</summary>
public abstract class HomeStoreContractTests : IAsyncLifetime
{
    private HomeStores? _stores;

    protected abstract Task<HomeStores?> CreateStoresAsync();

    protected virtual ValueTask DisposeStoresAsync() => ValueTask.CompletedTask;

    public async ValueTask InitializeAsync() => _stores = await CreateStoresAsync();

    public ValueTask DisposeAsync() => DisposeStoresAsync();

    private HomeStores Stores
    {
        get
        {
            Assert.SkipWhen(_stores is null, "The store's server is not available.");
            return _stores!;
        }
    }

    // Recent, so that a server which expires old records keeps them during the test.
    private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

    [Fact]
    public async Task AConnectionKeepsTheEncryptedTokenAndItsHealth()
    {
        var token = TestContext.Current.CancellationToken;
        var store = Stores.Connections;
        var connection = new HomeConnection("a", new Uri("http://192.168.0.20:8123"), new EncryptedValue("cipher", "iv"), "a1b2", Now);
        await store.UpsertAsync(connection, token);

        Assert.Equal(connection, await store.GetAsync("a", token));
        Assert.Null(await store.GetAsync("b", token));
        Assert.Single(await store.ListAllAsync(token));

        await store.SetHealthAsync("a", new HomeHealth(HomeConnectionStatus.Connected, Now), token);
        await store.SetHealthAsync("a", new HomeHealth(HomeConnectionStatus.Unreachable), token);
        await store.SetHealthAsync("b", new HomeHealth(HomeConnectionStatus.Connected, Now), token);

        var saved = (await store.GetAsync("a", token))!;
        Assert.Equal(HomeConnectionStatus.Unreachable, saved.Status);
        Assert.Equal(Now, saved.LastSeenAt);
        Assert.Null(await store.GetAsync("b", token));
        Assert.True(await store.DeleteAsync("a", token));
        Assert.False(await store.DeleteAsync("a", token));
    }

    [Fact]
    public async Task GrantsAndSettingsBelongToOneTenantAndSubject()
    {
        var token = TestContext.Current.CancellationToken;
        var store = Stores.Grants;
        var user = HomeGrantSubject.User("u1");
        var guests = HomeGrantSubject.For(HomeProfile.Guest);
        await store.SetGrantsAsync("a", user, ["light.sala", "light.sala", "fan.quarto"], token);
        await store.SetGrantsAsync("a", guests, ["light.sala"], token);

        Assert.Equal(["fan.quarto", "light.sala"], (await store.GetGrantsAsync("a", user, token)).Order(StringComparer.Ordinal));
        Assert.Single(await store.GetGrantsAsync("a", guests, token));
        Assert.Empty(await store.GetGrantsAsync("b", user, token));

        await store.SetGrantsAsync("a", user, [], token);
        Assert.Empty(await store.GetGrantsAsync("a", user, token));

        await store.UpsertSettingsAsync("a", new HomeEntitySettings("light.sala"), token);
        var raised = new HomeEntitySettings("light.sala") { RaisedRisk = HomeRiskClass.High, ReviewedAt = Now };
        await store.UpsertSettingsAsync("a", raised, token);

        Assert.Equal(raised, Assert.Single(await store.ListSettingsAsync("a", token)));
        Assert.Empty(await store.ListSettingsAsync("b", token));
    }

    [Fact]
    public async Task LimitsAreSavedPerTenant()
    {
        var token = TestContext.Current.CancellationToken;
        var limits = new HomeLimits { ActionsPerUserPerMinute = 5, MinEntityActionInterval = TimeSpan.FromSeconds(0.5) };
        await Stores.Limits.UpsertAsync("a", limits, token);

        Assert.Equal(limits, await Stores.Limits.GetAsync("a", token));
        Assert.Null(await Stores.Limits.GetAsync("b", token));
    }

    [Fact]
    public async Task TheAuditIsSearchedNewestFirstInPagesAndPurged()
    {
        var token = TestContext.Current.CancellationToken;
        var audit = Stores.Audit;
        var adult = HomeActor.ForUser("a", "u1", HomeProfile.Adult, HomeChannel.Alexa, isVoice: true, voiceRecognized: true);
        var guest = HomeActor.ForUnrecognizedVoice("a", HomeChannel.Alexa);
        var other = HomeActor.ForUser("b", "u1", HomeProfile.Adult, HomeChannel.Console);
        var oldest = Entry(adult, "light.sala", Now.AddHours(-2)) with
        {
            Data = new Dictionary<string, object?> { ["brightness"] = 50 },
            StateBefore = "off",
            StateAfter = "on",
            Duration = TimeSpan.FromMilliseconds(120),
            ApprovalId = "ap1"
        };
        var middle = Entry(guest, "fan.quarto", Now.AddHours(-1));
        var newest = Entry(adult, "light.sala", Now);
        foreach (var entry in new[] { middle, oldest, newest, Entry(other, "light.sala", Now) })
        {
            await audit.WriteAsync(entry, token);
        }

        var first = await audit.QueryAsync("a", new HomeAuditFilter { Limit = 2 }, token);
        Assert.Equal([newest.Id, middle.Id], first.Items.Select(entry => entry.Id));
        var second = await audit.QueryAsync("a", new HomeAuditFilter { Limit = 2, Cursor = first.NextCursor }, token);
        Assert.Null(second.NextCursor);
        var saved = Assert.Single(second.Items);
        Assert.Equal(oldest.Actor, saved.Actor);
        Assert.Equal(oldest.At, saved.At);
        Assert.Equal("50", saved.Data["brightness"]!.ToString());
        Assert.Equal(("off", "on", "ap1"), (saved.StateBefore, saved.StateAfter, saved.ApprovalId));
        Assert.Equal(oldest.Duration, saved.Duration);

        Assert.Equal(2, (await audit.QueryAsync("a", new HomeAuditFilter { UserId = "u1" }, token)).Items.Count);
        Assert.Single((await audit.QueryAsync("a", new HomeAuditFilter { EntityId = "fan.quarto" }, token)).Items);
        Assert.Empty((await audit.QueryAsync("a", new HomeAuditFilter { Channel = HomeChannel.Console }, token)).Items);
        var window = await audit.QueryAsync("a", new HomeAuditFilter { From = middle.At, Before = newest.At }, token);
        Assert.Equal(middle.Id, Assert.Single(window.Items).Id);

        Assert.Equal(1, await audit.PurgeBeforeAsync("a", middle.At, token));
        Assert.Equal(2, (await audit.QueryAsync("a", new HomeAuditFilter(), token)).Items.Count);
        Assert.Single((await audit.QueryAsync("b", new HomeAuditFilter(), token)).Items);
    }

    private static HomeAuditEntry Entry(HomeActor actor, string entityId, DateTimeOffset at)
        => new(Guid.NewGuid(), at, actor, entityId, "turn_on", HomeRiskClass.Low, HomeAuditResult.Succeeded);
}
