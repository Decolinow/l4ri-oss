using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Runtime.Retrieval.Infrastructure.InMemory;

namespace Lari.AI.ContractTests;

public sealed class InMemoryRagImportSettingsStoreContractTests : RagImportSettingsStoreContractTests
{
    protected override Task<IRagImportSettingsStore?> CreateStoreAsync()
        => Task.FromResult<IRagImportSettingsStore?>(new InMemoryRagImportSettingsStore());
}
