using Lari.AI.ContractTests.Runs;
using Lari.AI.Core.Shared.Concurrency;

namespace Lari.Samples.Common.Tests;

/// <summary>Runs the shared fencing-token contract against the in-memory lock service the offline samples use.</summary>
public sealed class InMemoryDistributedLockFencingContractTests : DistributedLockFencingContractTests
{
    protected override Task<IDistributedLockService?> CreateLockServiceAsync()
        => Task.FromResult<IDistributedLockService?>(new InMemoryDistributedLockService());
}
