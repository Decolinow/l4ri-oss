using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Runtime.Retrieval.Application;

namespace Lari.AI.ContractTests;

public sealed class DefaultRagServiceContractTests : RagServiceContractTests
{
    protected override Task<IRagService?> CreateServiceAsync()
        => Task.FromResult<IRagService?>(new DefaultRagService(VectorStore, EmbeddingGenerator));
}
