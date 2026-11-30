using Lari.AI.Core.Modules.Ports;
using Lari.AI.Storage.Infrastructure;

namespace Lari.AI.ContractTests;

public sealed class InMemoryStoragePreferenceStoreContractTests : StoragePreferenceStoreContractTests
{
    protected override Task<IStoragePreferenceStore?> CreateStoreAsync()
        => Task.FromResult<IStoragePreferenceStore?>(new InMemoryStoragePreferenceStore());
}
