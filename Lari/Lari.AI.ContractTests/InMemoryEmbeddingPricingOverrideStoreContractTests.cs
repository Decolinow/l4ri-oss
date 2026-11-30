using Lari.AI.Core.Billing.Ports;
using Lari.AI.Runtime.Billing.Infrastructure.InMemory;

namespace Lari.AI.ContractTests;

public sealed class InMemoryEmbeddingPricingOverrideStoreContractTests : EmbeddingPricingOverrideStoreContractTests
{
    protected override Task<IEmbeddingPricingOverrideStore?> CreateStoreAsync()
        => Task.FromResult<IEmbeddingPricingOverrideStore?>(new InMemoryEmbeddingPricingOverrideStore());
}
