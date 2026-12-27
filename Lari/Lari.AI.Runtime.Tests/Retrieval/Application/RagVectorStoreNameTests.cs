using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Runtime.Retrieval.Application;
using Lari.AI.Runtime.Retrieval.Infrastructure.InMemory;
using Lari.AI.Runtime.Tests.Retrieval.Domain;
using Lari.AI.VectorStorage.InMemory.Storage;
using Xunit;

namespace Lari.AI.Runtime.Tests.Retrieval.Application;

/// <summary>The name of the vector store of a new collection: within the length the stores accept, with the whole collection id.</summary>
public sealed class RagVectorStoreNameTests
{
    [Fact]
    public async Task ALongTenantAndName_DoNotCutTheCollectionId()
    {
        var ct = TestContext.Current.CancellationToken;
        var vectors = new InMemoryVectorStore();
        var service = new DefaultRagManagementService(
            new InMemoryRagCatalogStore(), vectors, new DefaultRagService(vectors, new CapturingEmbeddingGenerator()),
            new Lari.AI.Documents.Chunking.MarkdownAwareChunker(), defaultEmbeddingDimensions: 2);
        var tenant = new string('t', 60);

        var first = await service.CreateCollectionAsync(tenant, new SaveRagCollectionCommand(new string('n', 60), "d", 2), ct);

        Assert.True(first.VectorStoreName.Length <= 63);
        Assert.EndsWith(first.Id.ToString("N"), first.VectorStoreName, StringComparison.Ordinal);
    }
}
