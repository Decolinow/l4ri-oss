using Lari.AI.Core.BackgroundActions.Ports;
using Lari.AI.Runtime.BackgroundActions;

namespace Lari.AI.ContractTests.BackgroundActions;

public sealed class InMemoryBackgroundActionStoreContractTests : BackgroundActionStoreContractTests
{
    protected override Task<IBackgroundActionStore?> CreateStoreAsync()
        => Task.FromResult<IBackgroundActionStore?>(new InMemoryBackgroundActionStore());
}
