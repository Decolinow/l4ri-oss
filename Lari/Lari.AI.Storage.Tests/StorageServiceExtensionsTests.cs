using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Storage.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Storage.Tests;

public sealed class StorageServiceExtensionsTests
{
    [Fact]
    public void AddLariStorage_RegistersTheInMemoryPreferenceStoreByDefault()
    {
        var services = new ServiceCollection();
        services.AddLariStorage();

        using var provider = services.BuildServiceProvider();

        Assert.IsType<InMemoryStoragePreferenceStore>(provider.GetRequiredService<IStoragePreferenceStore>());
    }

    [Fact]
    public void AddLariStorage_KeepsAHostStoreRegisteredBefore()
    {
        var custom = new CustomStore();
        var services = new ServiceCollection();
        services.AddSingleton<IStoragePreferenceStore>(custom);
        services.AddLariStorage();

        using var provider = services.BuildServiceProvider();

        Assert.Same(custom, provider.GetRequiredService<IStoragePreferenceStore>());
    }

    [Fact]
    public void AddLariStorage_KeepsAHostStoreRegisteredAfter()
    {
        var custom = new CustomStore();
        var services = new ServiceCollection();
        services.AddLariStorage();
        services.AddSingleton<IStoragePreferenceStore>(custom);

        using var provider = services.BuildServiceProvider();

        Assert.Same(custom, provider.GetRequiredService<IStoragePreferenceStore>());
    }

    private sealed class CustomStore : IStoragePreferenceStore
    {
        public ValueTask<StoragePreferenceRecord?> GetAsync(string tenantId, string usage, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<StoragePreferenceRecord?>(null);

        public ValueTask<IReadOnlyList<StoragePreferenceRecord>> ListAsync(string tenantId, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<IReadOnlyList<StoragePreferenceRecord>>([]);

        public ValueTask UpsertAsync(StoragePreferenceRecord record, CancellationToken cancellationToken = default)
            => ValueTask.CompletedTask;

        public ValueTask<bool> DeleteAsync(string tenantId, string usage, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(false);
    }
}
