using Lari.AI.Core.Identity.Configuration;
using Lari.AI.Core.Identity.Ports;
using Xunit;

namespace Lari.AI.ContractTests;

/// <summary>
/// Behavioral contract every <see cref="ISystemSettingsStore"/> adapter must
/// satisfy: an unconfigured tenant resolves to the defaults (including the
/// default presentation settings), an upsert round-trips every field including
/// the presentation settings, and tenants stay isolated. See
/// <see cref="ModuleEnablementStoreContractTests"/> for the subclassing pattern.
/// </summary>
public abstract class SystemSettingsStoreContractTests : IAsyncLifetime
{
    private ISystemSettingsStore? _store;

    protected abstract Task<ISystemSettingsStore?> CreateStoreAsync();

    protected virtual ValueTask DisposeStoreAsync() => ValueTask.CompletedTask;

    public async ValueTask InitializeAsync() => _store = await CreateStoreAsync();

    public ValueTask DisposeAsync() => DisposeStoreAsync();

    [Fact]
    public async Task GetAsync_WhenNoRecordExists_ReturnsDefaultsWithDefaultPresentation()
    {
        var store = RequireStore();
        var tenantId = NewId();

        var settings = await store.GetAsync(tenantId, TestContext.Current.CancellationToken);

        Assert.Equal(tenantId, settings.TenantId, ignoreCase: true);
        Assert.Equal("en-US", settings.Presentation.Locale);
        Assert.Null(settings.Presentation.Currency);
        Assert.Equal("UTC", settings.Presentation.TimeZone);
    }

    [Fact]
    public async Task UpsertAsync_ThenGetAsync_RoundTripsPresentationSettings()
    {
        var store = RequireStore();
        var tenantId = NewId();
        var settings = LariSystemSettings.CreateDefault(tenantId) with
        {
            Presentation = TenantPresentationSettings.Create("pt-BR", "BRL", "America/Sao_Paulo"),
            UpdatedBy = "admin-1"
        };

        await store.UpsertAsync(settings, TestContext.Current.CancellationToken);
        var loaded = await store.GetAsync(tenantId, TestContext.Current.CancellationToken);

        Assert.Equal("pt-BR", loaded.Presentation.Locale);
        Assert.Equal("BRL", loaded.Presentation.Currency);
        Assert.Equal("America/Sao_Paulo", loaded.Presentation.TimeZone);
        Assert.Equal("admin-1", loaded.UpdatedBy);
    }

    [Fact]
    public async Task UpsertAsync_PreservesOtherSettingsAndTenantIsolation()
    {
        var store = RequireStore();
        var tenantId = NewId();
        var otherTenantId = NewId();
        var settings = LariSystemSettings.CreateDefault(tenantId) with
        {
            SelfRegistrationEnabled = false,
            DefaultAgentContext = new DefaultAgentContextSettings { Enabled = false },
            Presentation = TenantPresentationSettings.Create("fr-FR", "EUR", "Europe/Paris")
        };

        await store.UpsertAsync(settings, TestContext.Current.CancellationToken);
        var loaded = await store.GetAsync(tenantId, TestContext.Current.CancellationToken);
        var other = await store.GetAsync(otherTenantId, TestContext.Current.CancellationToken);

        Assert.False(loaded.SelfRegistrationEnabled);
        Assert.False(loaded.DefaultAgentContext.Enabled);
        Assert.Equal("fr-FR", loaded.Presentation.Locale);
        Assert.Equal("en-US", other.Presentation.Locale);
        Assert.Null(other.Presentation.Currency);
    }

    [Fact]
    public async Task UpsertAsync_ClearsCurrencyWhenSetBackToNone()
    {
        var store = RequireStore();
        var tenantId = NewId();
        var withCurrency = LariSystemSettings.CreateDefault(tenantId) with
        {
            Presentation = TenantPresentationSettings.Create("en-GB", "GBP", null)
        };
        await store.UpsertAsync(withCurrency, TestContext.Current.CancellationToken);

        await store.UpsertAsync(
            withCurrency with { Presentation = TenantPresentationSettings.Create("en-GB", null, null) },
            TestContext.Current.CancellationToken);
        var loaded = await store.GetAsync(tenantId, TestContext.Current.CancellationToken);

        Assert.Null(loaded.Presentation.Currency);
        Assert.Equal("en-GB", loaded.Presentation.Locale);
    }

    private static string NewId() => $"tenant-contract-{Guid.NewGuid():N}";

    private ISystemSettingsStore RequireStore()
    {
        if (_store is null)
        {
            Assert.Skip("This adapter's backing infrastructure is not reachable.");
        }

        return _store;
    }
}
