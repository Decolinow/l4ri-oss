using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Xunit;

namespace Lari.AI.ContractTests;

/// <summary>
/// Behavioral contract every <see cref="IRagImportSettingsStore"/> adapter must
/// satisfy: unset settings resolve to defined defaults and settings are
/// tenant-isolated.
/// </summary>
public abstract class RagImportSettingsStoreContractTests : IAsyncLifetime
{
    private IRagImportSettingsStore? _store;

    protected abstract Task<IRagImportSettingsStore?> CreateStoreAsync();

    protected virtual ValueTask DisposeStoreAsync() => ValueTask.CompletedTask;

    public async ValueTask InitializeAsync() => _store = await CreateStoreAsync();

    public ValueTask DisposeAsync() => DisposeStoreAsync();

    [Fact]
    public async Task GetAsync_WhenUnset_ReturnsDefaultSettings()
    {
        var store = RequireStore();
        var tenantId = NewTenantId();

        var settings = await store.GetAsync(
            tenantId,
            TestContext.Current.CancellationToken);

        Assert.Equal(tenantId, settings.TenantId);
        Assert.Equal(10, settings.MaxUploadBatchSize);
        Assert.Equal(25, settings.MaxFileSizeMb);
        Assert.Contains(".txt", settings.AllowedExtensions);
    }

    [Fact]
    public async Task UpsertAsync_ThenGetAsync_RoundTripsTheSettings()
    {
        var store = RequireStore();
        var tenantId = NewTenantId();
        var settings = RagImportSettings.CreateDefault(tenantId) with
        {
            MaxUploadBatchSize = 50,
            MaxFileSizeMb = 5,
            AllowedExtensions = [".txt", ".md"]
        };

        await store.UpsertAsync(settings, TestContext.Current.CancellationToken);
        var loaded = await store.GetAsync(
            tenantId,
            TestContext.Current.CancellationToken);

        Assert.Equal(50, loaded.MaxUploadBatchSize);
        Assert.Equal(5, loaded.MaxFileSizeMb);
        Assert.Equal([".txt", ".md"], loaded.AllowedExtensions);
    }

    [Fact]
    public async Task GetAsync_IsTenantIsolated()
    {
        var store = RequireStore();
        var tenantId = NewTenantId();
        await store.UpsertAsync(
            RagImportSettings.CreateDefault(tenantId) with { MaxUploadBatchSize = 2 },
            TestContext.Current.CancellationToken);

        var other = await store.GetAsync(
            NewTenantId(),
            TestContext.Current.CancellationToken);

        Assert.Equal(10, other.MaxUploadBatchSize);
    }

    private static string NewTenantId() => $"tenant-rag-import-{Guid.NewGuid():N}";

    private IRagImportSettingsStore RequireStore()
    {
        if (_store is null)
        {
            Assert.Skip("This adapter's backing infrastructure is not reachable.");
        }

        return _store;
    }
}
