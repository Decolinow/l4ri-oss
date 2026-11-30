using Lari.AI.Core.Identity.Ports;
using Lari.AI.Runtime.Identity.Infrastructure.InMemory;

namespace Lari.AI.ContractTests;

public sealed class InMemorySystemSettingsStoreContractTests : SystemSettingsStoreContractTests
{
    protected override Task<ISystemSettingsStore?> CreateStoreAsync()
        => Task.FromResult<ISystemSettingsStore?>(new InMemorySystemSettingsStore());
}
