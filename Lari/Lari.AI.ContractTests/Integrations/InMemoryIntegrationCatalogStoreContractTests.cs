using Lari.AI.Core.Integrations.Ports;
using Lari.AI.Runtime.Integrations.Infrastructure.InMemory;

namespace Lari.AI.ContractTests.Integrations;

public sealed class InMemoryIntegrationCatalogStoreContractTests : IntegrationCatalogStoreContractTests
{
    protected override Task<IIntegrationCatalogStore?> CreateStoreAsync()
        => Task.FromResult<IIntegrationCatalogStore?>(new InMemoryIntegrationCatalogStore());
}
