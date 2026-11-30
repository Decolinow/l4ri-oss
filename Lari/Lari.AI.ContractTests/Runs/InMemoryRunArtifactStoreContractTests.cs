using Lari.AI.Core.Runs.Ports;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;

namespace Lari.AI.ContractTests.Runs;

public sealed class InMemoryRunArtifactStoreContractTests : RunArtifactStoreContractTests
{
    protected override Task<IRunArtifactStore?> CreateStoreAsync()
        => Task.FromResult<IRunArtifactStore?>(new InMemoryRunArtifactStore());
}
