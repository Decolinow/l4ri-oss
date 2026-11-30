using Lari.AI.Storage.Infrastructure;
using Lari.AI.Storage.Ports;
using Lari.AI.Storage.Tests.ContractTests;
using Lari.AI.Storage.Tests.Support;

namespace Lari.AI.Storage.Tests;

/// <summary>
/// Runs the <see cref="ObjectStorageContractTests"/> suite through two <see cref="PrefixedObjectStorage"/>
/// layers (base path, then tenant segment), so the decorator keeps every behaviour of the port.
/// </summary>
public sealed class PrefixedObjectStorageContractTests : ObjectStorageContractTests
{
    protected override Task<IObjectStorage?> CreateStorageAsync()
    {
        var basePath = new PrefixedObjectStorage(
            new InMemoryObjectStorage("storage-inmemory"), "lari/prod", StorageLayoutMarker.FileName);
        return Task.FromResult<IObjectStorage?>(new PrefixedObjectStorage(basePath, "tenant-a"));
    }
}
