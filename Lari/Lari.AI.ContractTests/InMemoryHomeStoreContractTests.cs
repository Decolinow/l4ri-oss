using Lari.AI.Core.Home.InMemory;

namespace Lari.AI.ContractTests;

/// <summary>Runs the shared home suite against the in-memory stores.</summary>
public sealed class InMemoryHomeStoreContractTests : HomeStoreContractTests
{
    protected override Task<HomeStores?> CreateStoresAsync()
        => Task.FromResult<HomeStores?>(new HomeStores(
            new InMemoryHomeConnectionStore(),
            new InMemoryHomeEntityGrantStore(),
            new InMemoryHomeLimitsStore(),
            new InMemoryHomeAuditStore()));
}
