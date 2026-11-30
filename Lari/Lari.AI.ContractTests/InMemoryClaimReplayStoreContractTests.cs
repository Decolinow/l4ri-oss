using Lari.AI.Core.Shared.Concurrency;
using Lari.AI.Distribution.Infrastructure.InMemory;

namespace Lari.AI.ContractTests;

public sealed class InMemoryClaimReplayStoreContractTests : ClaimReplayStoreContractTests
{
    protected override Task<IClaimReplayStore?> CreateStoreAsync()
        => Task.FromResult<IClaimReplayStore?>(new InMemoryClaimReplayStore());
}
