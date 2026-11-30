using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Modules.Ports;
using Xunit;

namespace Lari.AI.ContractTests;

public abstract class ModuleConfigStoreContractTests : IAsyncLifetime
{
    private IModuleConfigStore? _store;

    protected abstract Task<IModuleConfigStore?> CreateStoreAsync();

    protected virtual ValueTask DisposeStoreAsync() => ValueTask.CompletedTask;

    public async ValueTask InitializeAsync() => _store = await CreateStoreAsync();

    public ValueTask DisposeAsync() => DisposeStoreAsync();

    [Fact]
    public async Task GetAsync_WhenNoRecordExists_ReturnsNull()
    {
        var store = RequireStore();
        var tenantId = NewId("tenant");
        var moduleName = NewId("module");

        var value = await store.GetAsync(tenantId, moduleName, "ApiKey", TestContext.Current.CancellationToken);

        Assert.Null(value);
    }

    [Fact]
    public async Task UpsertAsync_ThenGetAsync_RoundTripsTheValue()
    {
        var store = RequireStore();
        var tenantId = NewId("tenant");
        var moduleName = NewId("module");
        var value = new ModuleConfigValue(
            tenantId, moduleName, "ApiKey", "sk-test-123",
            IsSecret: true, DateTimeOffset.UtcNow, "admin-1");

        await store.UpsertAsync(value, TestContext.Current.CancellationToken);
        var loaded = await store.GetAsync(tenantId, moduleName, "ApiKey", TestContext.Current.CancellationToken);

        Assert.NotNull(loaded);
        Assert.Equal("sk-test-123", loaded!.Value);
        Assert.Equal("admin-1", loaded.UpdatedBy);
    }

    [Fact]
    public async Task ListAsync_IsScopedToTenantAndModule()
    {
        var store = RequireStore();
        var tenantId = NewId("tenant");
        var otherTenant = NewId("tenant");
        var moduleName = NewId("module");

        await store.UpsertAsync(new ModuleConfigValue(
            tenantId, moduleName, "ApiKey", "v1", false, DateTimeOffset.UtcNow, "admin"),
            TestContext.Current.CancellationToken);
        await store.UpsertAsync(new ModuleConfigValue(
            otherTenant, moduleName, "ApiKey", "v2", false, DateTimeOffset.UtcNow, "admin"),
            TestContext.Current.CancellationToken);

        var records = await store.ListAsync(tenantId, moduleName, TestContext.Current.CancellationToken);

        var match = Assert.Single(records);
        Assert.Equal(tenantId, match.TenantId);
    }

    [Fact]
    public async Task UpsertAsync_OverwritesPreviousValue()
    {
        var store = RequireStore();
        var tenantId = NewId("tenant");
        var moduleName = NewId("module");

        await store.UpsertAsync(new ModuleConfigValue(
            tenantId, moduleName, "ApiKey", "old-value", false, DateTimeOffset.UtcNow, "admin-1"),
            TestContext.Current.CancellationToken);
        await store.UpsertAsync(new ModuleConfigValue(
            tenantId, moduleName, "ApiKey", "new-value", false, DateTimeOffset.UtcNow, "admin-2"),
            TestContext.Current.CancellationToken);

        var loaded = await store.GetAsync(tenantId, moduleName, "ApiKey", TestContext.Current.CancellationToken);

        Assert.NotNull(loaded);
        Assert.Equal("new-value", loaded!.Value);
        Assert.Equal("admin-2", loaded.UpdatedBy);
    }

    private static string NewId(string prefix) => $"{prefix}-contract-{Guid.NewGuid():N}";

    private IModuleConfigStore RequireStore()
    {
        if (_store is null)
        {
            Assert.Skip("This adapter's backing infrastructure is not reachable.");
        }

        return _store;
    }
}
