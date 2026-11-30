using Lari.AI.ContractTests.Retrieval;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.VectorStorage.Qdrant.Storage;
using Qdrant.Client;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>Runs the shared <see cref="VectorStoreContractTests"/> suite against a real Qdrant instance.</summary>
public sealed class QdrantVectorStoreContractTests : VectorStoreContractTests
{
    private QdrantClient? _client;

    protected override async Task<IVectorStore?> CreateStoreAsync()
    {
        _client = await IntegrationInfrastructure.TryConnectQdrantAsync();
        return _client is null ? null : new QdrantVectorStore(_client);
    }

    protected override ValueTask DisposeStoreAsync()
    {
        _client?.Dispose();
        return ValueTask.CompletedTask;
    }
}
