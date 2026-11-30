using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Modules.Ports;
using Xunit;

namespace Lari.AI.ContractTests;

/// <summary>
/// Behavioral contract every <see cref="IStoragePreferenceStore"/> adapter must
/// satisfy: tenant-scoped preference per usage, case-insensitive and trimmed
/// tenant and usage keys, replace on upsert, and tenant isolation. Each test
/// uses a fresh random tenant id so adapters that share infrastructure across
/// tests stay isolated.
/// </summary>
public abstract class StoragePreferenceStoreContractTests : IAsyncLifetime
{
    private static readonly DateTimeOffset UpdatedAt = new(2026, 5, 6, 7, 8, 9, TimeSpan.Zero);

    private IStoragePreferenceStore? _store;

    protected abstract Task<IStoragePreferenceStore?> CreateStoreAsync();

    protected virtual ValueTask DisposeStoreAsync() => ValueTask.CompletedTask;

    public async ValueTask InitializeAsync() => _store = await CreateStoreAsync();

    public ValueTask DisposeAsync() => DisposeStoreAsync();

    [Fact]
    public async Task GetAsync_WhenUnset_ReturnsNull()
    {
        var store = RequireStore();

        var record = await store.GetAsync(
            NewTenantId(),
            "channel-media",
            TestContext.Current.CancellationToken);

        Assert.Null(record);
    }

    [Fact]
    public async Task UpsertAsync_ThenGetAsync_RoundTripsEveryField()
    {
        var store = RequireStore();
        var tenantId = NewTenantId();
        var record = new StoragePreferenceRecord(tenantId, "channel-media", "aws-s3", UpdatedAt, "admin@example.test");

        await store.UpsertAsync(record, TestContext.Current.CancellationToken);
        var loaded = await store.GetAsync(
            tenantId,
            "channel-media",
            TestContext.Current.CancellationToken);

        Assert.NotNull(loaded);
        Assert.Equal(tenantId, loaded!.TenantId);
        Assert.Equal("channel-media", loaded.Usage);
        Assert.Equal("aws-s3", loaded.ProviderName);
        Assert.Equal(UpdatedAt, loaded.UpdatedAt);
        Assert.Equal("admin@example.test", loaded.UpdatedBy);
    }

    [Fact]
    public async Task UpsertAsync_ForTheSameKey_ReplacesThePreviousRecord()
    {
        var store = RequireStore();
        var tenantId = NewTenantId();
        await store.UpsertAsync(
            new StoragePreferenceRecord(tenantId, "channel-media", "aws-s3", UpdatedAt, "first"),
            TestContext.Current.CancellationToken);
        await store.UpsertAsync(
            new StoragePreferenceRecord(tenantId, "channel-media", "gcp-gcs", UpdatedAt.AddHours(1), "second"),
            TestContext.Current.CancellationToken);

        var loaded = await store.GetAsync(
            tenantId,
            "channel-media",
            TestContext.Current.CancellationToken);
        var listed = await store.ListAsync(tenantId, TestContext.Current.CancellationToken);

        Assert.Equal("gcp-gcs", loaded!.ProviderName);
        Assert.Equal("second", loaded.UpdatedBy);
        Assert.Equal(UpdatedAt.AddHours(1), loaded.UpdatedAt);
        Assert.Single(listed);
    }

    [Fact]
    public async Task ListAsync_ReturnsOnlyTheTenantsPreferences_OrderedByUsage()
    {
        var store = RequireStore();
        var tenantId = NewTenantId();
        await store.UpsertAsync(
            new StoragePreferenceRecord(tenantId, "run-artifacts", "storage-local", UpdatedAt, "u"),
            TestContext.Current.CancellationToken);
        await store.UpsertAsync(
            new StoragePreferenceRecord(tenantId, "avatars", "aws-s3", UpdatedAt, "u"),
            TestContext.Current.CancellationToken);
        await store.UpsertAsync(
            new StoragePreferenceRecord(tenantId, "channel-media", "azure-blob", UpdatedAt, "u"),
            TestContext.Current.CancellationToken);
        await store.UpsertAsync(
            new StoragePreferenceRecord(NewTenantId(), "aaa-other", "aws-s3", UpdatedAt, "u"),
            TestContext.Current.CancellationToken);

        var listed = await store.ListAsync(tenantId, TestContext.Current.CancellationToken);

        Assert.Equal(
            ["avatars", "channel-media", "run-artifacts"],
            listed.Select(record => record.Usage));
        Assert.All(listed, record => Assert.Equal(tenantId, record.TenantId));
    }

    [Fact]
    public async Task DeleteAsync_ReturnsTrueOnceThenFalse()
    {
        var store = RequireStore();
        var tenantId = NewTenantId();
        await store.UpsertAsync(
            new StoragePreferenceRecord(tenantId, "channel-media", "aws-s3", UpdatedAt, "u"),
            TestContext.Current.CancellationToken);

        var first = await store.DeleteAsync(
            tenantId,
            "channel-media",
            TestContext.Current.CancellationToken);
        var second = await store.DeleteAsync(
            tenantId,
            "channel-media",
            TestContext.Current.CancellationToken);

        Assert.True(first);
        Assert.False(second);
        Assert.Null(await store.GetAsync(
            tenantId,
            "channel-media",
            TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task TenantAndUsageKeys_AreCaseInsensitiveAndTrimmed()
    {
        var store = RequireStore();
        var tenantId = NewTenantId();
        await store.UpsertAsync(
            new StoragePreferenceRecord(tenantId, "Channel-Media", "aws-s3", UpdatedAt, "u"),
            TestContext.Current.CancellationToken);
        var tenantVariant = $"  {tenantId.ToUpperInvariant()} ";

        var loaded = await store.GetAsync(
            tenantVariant,
            "  CHANNEL-media ",
            TestContext.Current.CancellationToken);
        var listed = await store.ListAsync(tenantVariant, TestContext.Current.CancellationToken);
        await store.UpsertAsync(
            new StoragePreferenceRecord(tenantVariant, " channel-media", "gcp-gcs", UpdatedAt, "u"),
            TestContext.Current.CancellationToken);
        var afterSecondUpsert = await store.ListAsync(tenantId, TestContext.Current.CancellationToken);
        var deleted = await store.DeleteAsync(
            tenantVariant,
            "CHANNEL-MEDIA",
            TestContext.Current.CancellationToken);

        Assert.NotNull(loaded);
        Assert.Equal("aws-s3", loaded!.ProviderName);
        Assert.Single(listed);
        Assert.Equal("gcp-gcs", Assert.Single(afterSecondUpsert).ProviderName);
        Assert.True(deleted);
        Assert.Null(await store.GetAsync(
            tenantId,
            "channel-media",
            TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task OtherTenant_NeverSeesThePreference()
    {
        var store = RequireStore();
        var tenantA = NewTenantId();
        var tenantB = NewTenantId();
        await store.UpsertAsync(
            new StoragePreferenceRecord(tenantA, "channel-media", "aws-s3", UpdatedAt, "u"),
            TestContext.Current.CancellationToken);

        var get = await store.GetAsync(tenantB, "channel-media", TestContext.Current.CancellationToken);
        var list = await store.ListAsync(tenantB, TestContext.Current.CancellationToken);
        var delete = await store.DeleteAsync(tenantB, "channel-media", TestContext.Current.CancellationToken);

        Assert.Null(get);
        Assert.Empty(list);
        Assert.False(delete);
        Assert.NotNull(await store.GetAsync(
            tenantA,
            "channel-media",
            TestContext.Current.CancellationToken));
    }

    private static string NewTenantId() => $"tenant-storage-pref-{Guid.NewGuid():N}";

    private IStoragePreferenceStore RequireStore()
    {
        if (_store is null)
        {
            Assert.Skip("This adapter's backing infrastructure is not reachable.");
        }

        return _store;
    }
}
