using Lari.AI.Core.Identity.Ports;
using Lari.AI.Runtime.Identity.Infrastructure.InMemory;

namespace Lari.AI.ContractTests.Identity;

public sealed class InMemoryLoginAttemptStoreContractTests : LoginAttemptStoreContractTests
{
    protected override Task<ILoginAttemptStore?> CreateStoreAsync(TimeProvider clock, TimeSpan entryLifetime)
        => Task.FromResult<ILoginAttemptStore?>(new InMemoryLoginAttemptStore(clock, entryLifetime));
}
