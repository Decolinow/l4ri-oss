using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Runtime.Retrieval.Application;

namespace Lari.AI.ContractTests.Retrieval;

public sealed class InMemoryKeywordRetrievalBackendContractTests : KeywordRetrievalBackendContractTests
{
    protected override bool ExpectedDurable => false;

    protected override Task<IKeywordRetrievalBackend?> CreateBackendAsync()
        => Task.FromResult<IKeywordRetrievalBackend?>(new InMemoryKeywordRetrievalBackend());
}
