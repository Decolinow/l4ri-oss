using Lari.AI.Core.ChannelSettings;
using Xunit;

namespace Lari.AI.ContractTests;

/// <summary>What every <see cref="IWhatsAppSettingsStore"/> must do.</summary>
public abstract class WhatsAppSettingsStoreContractTests : IAsyncLifetime
{
    private IWhatsAppSettingsStore? _store;

    protected abstract Task<IWhatsAppSettingsStore?> CreateStoreAsync();

    protected virtual ValueTask DisposeStoreAsync() => ValueTask.CompletedTask;

    public async ValueTask InitializeAsync() => _store = await CreateStoreAsync();

    public ValueTask DisposeAsync() => DisposeStoreAsync();

    private IWhatsAppSettingsStore Store
    {
        get
        {
            Assert.SkipWhen(_store is null, "The store's server is not available.");
            return _store!;
        }
    }

    [Fact]
    public async Task EachTenantKeepsItsOwnConfigurationAndNumber()
    {
        var token = TestContext.Current.CancellationToken;
        var first = new WhatsAppTenantSettings { TenantId = "a", Mode = WhatsAppMode.Meta, PhoneNumberId = "111" };
        var second = new WhatsAppTenantSettings { TenantId = "b", Mode = WhatsAppMode.Simulator, PhoneNumberId = "222" };

        Assert.True(await Store.TrySaveAsync(first, token));
        Assert.True(await Store.TrySaveAsync(second, token));

        Assert.Equal("a", (await Store.FindByPhoneNumberIdAsync("111", token))!.TenantId);
        Assert.Equal("b", (await Store.FindByPhoneNumberIdAsync("222", token))!.TenantId);
        Assert.Equal(WhatsAppMode.Simulator, (await Store.GetAsync("b", token))!.Mode);
        Assert.Null(await Store.GetAsync("c", token));
    }

    [Fact]
    public async Task ANumberBelongsToOneTenantUntilItIsReleased()
    {
        var token = TestContext.Current.CancellationToken;
        var owner = new WhatsAppTenantSettings { TenantId = "a", PhoneNumberId = "111" };
        var other = new WhatsAppTenantSettings { TenantId = "b", PhoneNumberId = "111" };

        Assert.True(await Store.TrySaveAsync(owner, token));
        Assert.False(await Store.TrySaveAsync(other, token));
        Assert.True(await Store.TrySaveAsync(owner with { PhoneNumberId = null }, token));
        Assert.True(await Store.TrySaveAsync(other, token));
        Assert.True(await Store.TrySaveAsync(new WhatsAppTenantSettings { TenantId = "c" }, token));
    }
}
