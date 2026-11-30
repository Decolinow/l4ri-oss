using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Modules.Ports;
using Xunit;

namespace Lari.AI.ContractTests;

/// <summary>
/// Behavioral contract every <see cref="IModuleEnablementStore"/> adapter must
/// satisfy: a tenant that never touched a module resolves to a disabled
/// default (so every tenant starts with every module turned off), an upsert
/// round-trips, and listing is scoped strictly to the requesting tenant. See
/// <see cref="MemoryPolicyStoreContractTests"/> for the subclassing pattern.
/// Each test uses a fresh random tenant/module id, so adapters that share
/// infrastructure across tests (e.g. a real Redis/Mongo instance) stay
/// isolated without needing per-test cleanup.
/// </summary>
public abstract class ModuleEnablementStoreContractTests : IAsyncLifetime
{
    private IModuleEnablementStore? _store;

    protected abstract Task<IModuleEnablementStore?> CreateStoreAsync();

    protected virtual ValueTask DisposeStoreAsync() => ValueTask.CompletedTask;

    public async ValueTask InitializeAsync() => _store = await CreateStoreAsync();

    public ValueTask DisposeAsync() => DisposeStoreAsync();

    [Fact]
    public async Task GetAsync_WhenNoRecordExists_ReturnsDisabledDefault()
    {
        var store = RequireStore();
        var tenantId = NewId("tenant");
        var moduleName = NewId("module");

        var record = await store.GetAsync(tenantId, moduleName, TestContext.Current.CancellationToken);

        Assert.False(record.IsEnabled);
        Assert.Equal(tenantId, record.TenantId);
        Assert.Equal(moduleName, record.ModuleName);
    }

    [Fact]
    public async Task UpsertAsync_ThenGetAsync_RoundTripsTheRecord()
    {
        var store = RequireStore();
        var tenantId = NewId("tenant");
        var moduleName = NewId("module");
        var record = new ModuleEnablementRecord(
            tenantId, moduleName, IsEnabled: true, DateTimeOffset.UtcNow, "admin-1");

        await store.UpsertAsync(record, TestContext.Current.CancellationToken);
        var loaded = await store.GetAsync(tenantId, moduleName, TestContext.Current.CancellationToken);

        Assert.True(loaded.IsEnabled);
        Assert.Equal("admin-1", loaded.UpdatedBy);
    }

    [Fact]
    public async Task ListAsync_OnlyIncludesRecordsForTheRequestedTenant()
    {
        var store = RequireStore();
        var tenantId = NewId("tenant");
        var otherTenantId = NewId("tenant");
        var moduleName = NewId("module");
        await store.UpsertAsync(
            new ModuleEnablementRecord(tenantId, moduleName, true, DateTimeOffset.UtcNow, "admin-1"),
            TestContext.Current.CancellationToken);
        await store.UpsertAsync(
            new ModuleEnablementRecord(otherTenantId, moduleName, true, DateTimeOffset.UtcNow, "admin-1"),
            TestContext.Current.CancellationToken);

        var records = await store.ListAsync(tenantId, TestContext.Current.CancellationToken);

        var match = Assert.Single(records);
        Assert.Equal(tenantId, match.TenantId);
    }

    [Fact]
    public async Task UpsertAsync_OverwritesThePreviousValueForTheSameTenantAndModule()
    {
        var store = RequireStore();
        var tenantId = NewId("tenant");
        var moduleName = NewId("module");
        await store.UpsertAsync(
            new ModuleEnablementRecord(tenantId, moduleName, true, DateTimeOffset.UtcNow, "admin-1"),
            TestContext.Current.CancellationToken);

        await store.UpsertAsync(
            new ModuleEnablementRecord(tenantId, moduleName, false, DateTimeOffset.UtcNow, "admin-2"),
            TestContext.Current.CancellationToken);
        var loaded = await store.GetAsync(tenantId, moduleName, TestContext.Current.CancellationToken);

        Assert.False(loaded.IsEnabled);
        Assert.Equal("admin-2", loaded.UpdatedBy);
    }

    private static string NewId(string prefix) => $"{prefix}-contract-{Guid.NewGuid():N}";

    private IModuleEnablementStore RequireStore()
    {
        if (_store is null)
        {
            Assert.Skip("This adapter's backing infrastructure is not reachable.");
        }

        return _store;
    }
}
