using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Runtime.Retrieval.Application;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace Lari.AI.Api.Tests;

/// <summary>
/// The RAG inspection routes through the host with the in-memory vector and graph stores and a faked entity extractor: create a
/// collection, ingest a document, read the collection, document and chunk views and the explorer's source links, and see the
/// tenant boundary and the no-graph answer.
/// </summary>
public sealed class CoreApiRagGraphJourneyTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task TheCollectionDocumentAndChunkViewsAnswerAndTheExplorerLinksBack()
    {
        var graph = new InMemoryGraphDocumentStore();
        await using var factory = new CoreApiFactory
        {
            TestServiceConfiguration = services =>
            {
                services.Replace(ServiceDescriptor.Singleton<IEmbeddingGenerator<string, Embedding<float>>>(new FixedEmbeddingGenerator()));
                services.Replace(ServiceDescriptor.Singleton<IGraphDocumentStore>(graph));
                services.RemoveAll<IEntityExtractor>();
                services.AddSingleton<IEntityExtractor>(new FakeExtractor());
            }
        };
        await using var tenantA = await CoreApiTestTenant.CreateAsync(factory);
        await using var tenantB = await CoreApiTestTenant.CreateAdditionalAsync(factory, tenantA);
        foreach (var tenant in new[] { tenantA, tenantB })
        {
            using var enable = await tenant.Client.PutAsJsonAsync("/api/admin/modules/in-memory-vector", new { isEnabled = true }, Ct);
            Assert.Equal(HttpStatusCode.OK, enable.StatusCode);
        }

        using var create = await tenantA.Client.PostAsJsonAsync(
            "/api/admin/rag/collections",
            new { name = $"graph-{Guid.NewGuid():N}", description = "d", embeddingDimensions = 3, isEnabled = true, embeddingModel = "model-a" },
            Ct);
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        using var created = JsonDocument.Parse(await create.Content.ReadAsStringAsync(Ct));
        var collectionId = created.RootElement.GetProperty("id").GetGuid();
        var document = await factory.Services.GetRequiredService<IRagManagementService>().AddDocumentAsync(
            collectionId,
            tenantA.TenantId,
            new SaveRagDocumentCommand("Handbook", "Policies", [], 3, "handbook.txt", "text/plain", "Refunds take five days."),
            Ct);
        Assert.Equal(RagDocumentStatus.Ready, document.Status);

        // The collection: the summary and the document list joined with the graph counts.
        var collection = await GetAsync(tenantA, $"/api/admin/rag/collections/{collectionId}/graph");
        Assert.True(collection.GetProperty("graphAvailable").GetBoolean());
        Assert.True(collection.GetProperty("extractionEnabled").GetBoolean());
        Assert.Equal(1, collection.GetProperty("summary").GetProperty("documents").GetInt32());
        Assert.True(collection.GetProperty("summary").GetProperty("entities").GetInt32() >= 1);
        var item = collection.GetProperty("documents").GetProperty("items").EnumerateArray().Single();
        Assert.Equal(document.Id, item.GetProperty("id").GetGuid());
        Assert.True(item.GetProperty("graphIndexed").GetBoolean());
        Assert.True(item.GetProperty("entityCount").GetInt32() >= 1);

        // The document: its chunks with the vector point ids of the catalog and the top entities.
        var documentView = await GetAsync(tenantA, $"/api/admin/rag/documents/{document.Id}/graph");
        Assert.True(documentView.GetProperty("document").GetProperty("indexed").GetBoolean());
        var chunk = documentView.GetProperty("chunks").GetProperty("items")[0];
        Assert.False(string.IsNullOrEmpty(chunk.GetProperty("vectorPointId").GetString()));
        Assert.True(chunk.GetProperty("found").GetBoolean());
        Assert.Contains("Refunds", chunk.GetProperty("excerpt").GetString());
        Assert.Equal("Refunds", documentView.GetProperty("entities")[0].GetProperty("name").GetString());

        // The chunk: the embedding record, and the vector only on request.
        var chunkView = await GetAsync(tenantA, $"/api/admin/rag/documents/{document.Id}/chunks/0");
        Assert.Equal(3, chunkView.GetProperty("embedding").GetProperty("dimensions").GetInt32());
        Assert.Equal("model-a", chunkView.GetProperty("embedding").GetProperty("embeddingModel").GetString());
        Assert.Equal(JsonValueKind.Null, chunkView.GetProperty("embedding").GetProperty("vector").ValueKind);
        var withVector = await GetAsync(tenantA, $"/api/admin/rag/documents/{document.Id}/chunks/0?includeVector=true");
        Assert.Equal(3, withVector.GetProperty("embedding").GetProperty("vector").GetArrayLength());

        // The explorer's entity detail links its sources to the RAG catalog.
        var entityId = documentView.GetProperty("entities")[0].GetProperty("id").GetString();
        var entity = await GetAsync(tenantA, $"/api/admin/graph/entities/{Uri.EscapeDataString(entityId!)}");
        var source = entity.GetProperty("sources")[0];
        Assert.Equal(collectionId, source.GetProperty("collectionId").GetGuid());
        Assert.Equal(chunk.GetProperty("vectorPointId").GetString(), source.GetProperty("vectorPointId").GetString());

        // 404 for another tenant, an unknown document and an index out of range; 400 for a limit out of range.
        using var otherTenant = await tenantB.Client.GetAsync($"/api/admin/rag/documents/{document.Id}/graph", Ct);
        Assert.Equal(HttpStatusCode.NotFound, otherTenant.StatusCode);
        using var otherCollection = await tenantB.Client.GetAsync($"/api/admin/rag/collections/{collectionId}/graph", Ct);
        Assert.Equal(HttpStatusCode.NotFound, otherCollection.StatusCode);
        using var outOfRange = await tenantA.Client.GetAsync($"/api/admin/rag/documents/{document.Id}/chunks/50", Ct);
        Assert.Equal(HttpStatusCode.NotFound, outOfRange.StatusCode);
        using var tooMany = await tenantA.Client.GetAsync($"/api/admin/rag/collections/{collectionId}/graph?limit=500", Ct);
        Assert.Equal(HttpStatusCode.BadRequest, tooMany.StatusCode);
    }

    [Fact]
    public async Task WithoutAGraphStoreTheViewsAnswer200WithGraphAvailableFalse()
    {
        await using var factory = new CoreApiFactory
        {
            TestServiceConfiguration = services =>
            {
                services.Replace(ServiceDescriptor.Singleton<IEmbeddingGenerator<string, Embedding<float>>>(new FixedEmbeddingGenerator()));
                services.Replace(ServiceDescriptor.Singleton<IGraphDocumentStore>(new NullGraphDocumentStore()));
                services.RemoveAll<IEntityExtractor>();
            }
        };
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        using var enable = await tenant.Client.PutAsJsonAsync("/api/admin/modules/in-memory-vector", new { isEnabled = true }, Ct);
        Assert.Equal(HttpStatusCode.OK, enable.StatusCode);
        using var create = await tenant.Client.PostAsJsonAsync(
            "/api/admin/rag/collections",
            new { name = $"nograph-{Guid.NewGuid():N}", description = "d", embeddingDimensions = 3, isEnabled = true, embeddingModel = "model-a" },
            Ct);
        using var created = JsonDocument.Parse(await create.Content.ReadAsStringAsync(Ct));
        var collectionId = created.RootElement.GetProperty("id").GetGuid();
        var document = await factory.Services.GetRequiredService<IRagManagementService>().AddDocumentAsync(
            collectionId,
            tenant.TenantId,
            new SaveRagDocumentCommand("Handbook", "Policies", [], 3, "handbook.txt", "text/plain", "Refunds take five days."),
            Ct);

        var collection = await GetAsync(tenant, $"/api/admin/rag/collections/{collectionId}/graph");
        Assert.False(collection.GetProperty("graphAvailable").GetBoolean());
        Assert.False(collection.GetProperty("extractionEnabled").GetBoolean());
        Assert.Equal(JsonValueKind.Null, collection.GetProperty("summary").ValueKind);
        var view = await GetAsync(tenant, $"/api/admin/rag/documents/{document.Id}/graph");
        Assert.False(view.GetProperty("graphAvailable").GetBoolean());
        Assert.Contains("Refunds", view.GetProperty("chunks").GetProperty("items")[0].GetProperty("excerpt").GetString());
        var chunk = await GetAsync(tenant, $"/api/admin/rag/documents/{document.Id}/chunks/0");
        Assert.Contains("Refunds", chunk.GetProperty("text").GetString());
        Assert.Equal(0, chunk.GetProperty("entities").GetArrayLength());

        // The explorer's own routes keep answering 501 for a store that cannot explore.
        using var explorer = await tenant.Client.GetAsync("/api/admin/graph/summary", Ct);
        Assert.Equal(HttpStatusCode.NotImplemented, explorer.StatusCode);
    }

    [Fact]
    public async Task TheRoutesNeedAnAuthenticatedAdministrator()
    {
        await using var factory = new CoreApiFactory();
        using var anonymous = factory.CreateClient();

        using var response = await anonymous.GetAsync($"/api/admin/rag/documents/{Guid.NewGuid()}/graph", Ct);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    private static async Task<JsonElement> GetAsync(CoreApiTestTenant tenant, string url)
    {
        using var response = await tenant.Client.GetAsync(url, Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
        return body.RootElement.Clone();
    }

    private sealed class FakeExtractor : IEntityExtractor
    {
        public string Name => "FakeExtractor";

        public Task<IReadOnlyList<GraphEntity>> ExtractAsync(string content, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<GraphEntity>>([new GraphEntity("entity-refunds", "Refunds", "topic", "refunds")]);
    }

    private sealed class FixedEmbeddingGenerator : IEmbeddingGenerator<string, Embedding<float>>
    {
        public EmbeddingGeneratorMetadata Metadata { get; } = new("fixed");

        public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
            IEnumerable<string> values,
            EmbeddingGenerationOptions? options = null,
            CancellationToken cancellationToken = default)
            => Task.FromResult(new GeneratedEmbeddings<Embedding<float>>(
                values.Select(_ => new Embedding<float>(new float[] { 1f, 0f, 0f }))));

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}
