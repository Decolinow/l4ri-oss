using Lari.AI.Core.Modules.Domain;
using Lari.AI.Storage.Infrastructure;
using Xunit;

namespace Lari.AI.Storage.Tests.Infrastructure;

public sealed class InMemoryStoragePreferenceStoreTests
{
    private const string Tenant = "tenant-pref-tests";

    [Fact]
    public async Task GetAsync_WhenUnset_ReturnsNull()
    {
        var store = new InMemoryStoragePreferenceStore();

        var record = await store.GetAsync(Tenant, "channel-media", TestContext.Current.CancellationToken);

        Assert.Null(record);
    }

    [Fact]
    public async Task UpsertAsync_ThenGetAsync_RoundTrips()
    {
        var store = new InMemoryStoragePreferenceStore();
        var record = new StoragePreferenceRecord(Tenant, "channel-media", "storage-other", DateTimeOffset.UtcNow, "admin");

        await store.UpsertAsync(record, TestContext.Current.CancellationToken);
        var loaded = await store.GetAsync(Tenant, "channel-media", TestContext.Current.CancellationToken);

        Assert.Equal(record, loaded);
    }

    [Fact]
    public async Task UpsertAsync_OverwritesPreviousValue()
    {
        var store = new InMemoryStoragePreferenceStore();
        await store.UpsertAsync(
            new StoragePreferenceRecord(Tenant, "channel-media", "storage-a", DateTimeOffset.UtcNow, "admin"),
            TestContext.Current.CancellationToken);
        await store.UpsertAsync(
            new StoragePreferenceRecord(Tenant, "channel-media", "storage-b", DateTimeOffset.UtcNow, "admin"),
            TestContext.Current.CancellationToken);

        var loaded = await store.GetAsync(Tenant, "channel-media", TestContext.Current.CancellationToken);

        Assert.Equal("storage-b", loaded!.ProviderName);
    }

    [Fact]
    public async Task ListAsync_IsScopedToTenant()
    {
        var store = new InMemoryStoragePreferenceStore();
        await store.UpsertAsync(
            new StoragePreferenceRecord(Tenant, "channel-media", "storage-a", DateTimeOffset.UtcNow, "admin"),
            TestContext.Current.CancellationToken);
        await store.UpsertAsync(
            new StoragePreferenceRecord("other-tenant", "channel-media", "storage-b", DateTimeOffset.UtcNow, "admin"),
            TestContext.Current.CancellationToken);

        var list = await store.ListAsync(Tenant, TestContext.Current.CancellationToken);

        var record = Assert.Single(list);
        Assert.Equal("storage-a", record.ProviderName);
    }

    [Fact]
    public async Task DeleteAsync_RemovesRecord_ReturnsTrue()
    {
        var store = new InMemoryStoragePreferenceStore();
        await store.UpsertAsync(
            new StoragePreferenceRecord(Tenant, "channel-media", "storage-a", DateTimeOffset.UtcNow, "admin"),
            TestContext.Current.CancellationToken);

        var deleted = await store.DeleteAsync(Tenant, "channel-media", TestContext.Current.CancellationToken);

        Assert.True(deleted);
        Assert.Null(await store.GetAsync(Tenant, "channel-media", TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task DeleteAsync_WhenUnset_ReturnsFalse()
    {
        var store = new InMemoryStoragePreferenceStore();

        var deleted = await store.DeleteAsync(Tenant, "channel-media", TestContext.Current.CancellationToken);

        Assert.False(deleted);
    }
}
