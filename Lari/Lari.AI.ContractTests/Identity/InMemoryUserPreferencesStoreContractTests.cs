using Lari.AI.Core.Identity.Ports;
using Lari.AI.Runtime.Identity.Infrastructure.InMemory;

namespace Lari.AI.ContractTests.Identity;

public sealed class InMemoryUserPreferencesStoreContractTests : UserPreferencesStoreContractTests
{
    protected override Task<IUserPreferencesStore?> CreateStoreAsync()
        => Task.FromResult<IUserPreferencesStore?>(new InMemoryUserPreferencesStore());
}
