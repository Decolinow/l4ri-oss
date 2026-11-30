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
/// <c>POST /api/admin/rag/documents/{id}/rebuild-graph</c> through the host with the in-memory graph store: a Ready document flagged
/// <c>graph_incomplete</c> gets its graph re-extracted from the indexed chunks, with no new embedding call.
/// </summary>
public sealed class CoreApiRagGraphRebuildJourneyTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task RebuildRoute_ReExtractsTheGraphOfAFlaggedDocumentWithoutEmbedding_AndScopesAndRefusesCorrectly()
    {
        var graph = new InMemoryGraphDocumentStore();
        var extractor = new SwitchableExtractor { Fail = true };
        var embeddings = new CountingEmbeddingGenerator();
        await using var factory = new CoreApiFactory
        {
            TestServiceConfiguration = services =>
            {
                services.Replace(ServiceDescriptor.Singleton<IEmbeddingGenerator<string, Embedding<float>>>(embeddings));
                services.Replace(ServiceDescriptor.Singleton<IGraphDocumentStore>(graph));
                services.RemoveAll<IEntityExtractor>();
                services.AddSingleton<IEntityExtractor>(extractor);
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
            new { name = $"rebuild-{Guid.NewGuid():N}", description = "d", embeddingDimensions = 3, isEnabled = true, embeddingModel = "model-a" },
            Ct);
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        using var created = JsonDocument.Parse(await create.Content.ReadAsStringAsync(Ct));
        var collectionId = created.RootElement.GetProperty("id").GetGuid();

        // Ingest while the extractor fails: the document is searchable (Ready) but flagged.
        var management = factory.Services.GetRequiredService<IRagManagementService>();
        var document = await management.AddDocumentAsync(
            collectionId,
            tenantA.TenantId,
            new SaveRagDocumentCommand("Handbook", "Policies", [], 3, "handbook.txt", "text/plain", "Refunds take five days."),
            Ct);
        Assert.Equal(RagDocumentStatus.Ready, document.Status);
        Assert.Equal("graph_incomplete", document.Warning);
        var embeddedBefore = embeddings.Calls;
        Assert.True(embeddedBefore > 0);
        extractor.Fail = false;

        // Unknown and other tenant's documents look the same: 404.
        using var unknown = await tenantA.Client.PostAsync($"/api/admin/rag/documents/{Guid.NewGuid()}/rebuild-graph", content: null, Ct);
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        using var otherTenant = await tenantB.Client.PostAsync($"/api/admin/rag/documents/{document.Id}/rebuild-graph", content: null, Ct);
        Assert.Equal(HttpStatusCode.NotFound, otherTenant.StatusCode);

        // A running rebuild answers 409 to a second request.
        var gate = extractor.BlockNextCalls();
        using var accepted = await tenantA.Client.PostAsync($"/api/admin/rag/documents/{document.Id}/rebuild-graph", content: null, Ct);
        Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
        using var acceptedBody = JsonDocument.Parse(await accepted.Content.ReadAsStringAsync(Ct));
        Assert.True(acceptedBody.RootElement.GetProperty("graphRebuildRunning").GetBoolean());
        Assert.Equal("graph_incomplete", acceptedBody.RootElement.GetProperty("warning").GetString());

        using var running = await tenantA.Client.PostAsync($"/api/admin/rag/documents/{document.Id}/rebuild-graph", content: null, Ct);
        Assert.Equal(HttpStatusCode.Conflict, running.StatusCode);
        Assert.Contains("rag_graph_rebuild_running", await running.Content.ReadAsStringAsync(Ct));

        // The list shows the running state while the rebuild waits.
        Assert.True((await ReadDocumentAsync(tenantA, collectionId, document.Id)).GetProperty("graphRebuildRunning").GetBoolean());

        gate.SetResult();
        JsonElement finished = default;
        for (var attempt = 0; attempt < 200; attempt++)
        {
            finished = await ReadDocumentAsync(tenantA, collectionId, document.Id);
            if (finished.GetProperty("warning").ValueKind == JsonValueKind.Null && !finished.GetProperty("graphRebuildRunning").GetBoolean())
            {
                break;
            }

            await Task.Delay(50, Ct);
        }

        Assert.Equal(JsonValueKind.Null, finished.GetProperty("warning").ValueKind);
        Assert.False(finished.GetProperty("graphRebuildRunning").GetBoolean());
        Assert.Equal("Ready", finished.GetProperty("status").GetString());
        // Only the graph was rebuilt: no new embedding call, and the graph now holds the document's entities.
        Assert.Equal(embeddedBefore, embeddings.Calls);
        var view = await graph.GetDocumentGraphAsync(tenantA.TenantId, document.Id, 10, Ct);
        Assert.NotNull(view);
        Assert.NotEmpty(view!.TopEntities);

        // Not Ready: 409 with its own code.
        var catalog = factory.Services.GetRequiredService<IRagCatalogStore>();
        var stored = (await catalog.GetDocumentAsync(document.Id, tenantA.TenantId, Ct))!;
        await catalog.UpsertDocumentAsync(stored with { Status = RagDocumentStatus.Failed }, Ct);
        using var notReady = await tenantA.Client.PostAsync($"/api/admin/rag/documents/{document.Id}/rebuild-graph", content: null, Ct);
        Assert.Equal(HttpStatusCode.Conflict, notReady.StatusCode);
        Assert.Contains("rag_document_not_ready", await notReady.Content.ReadAsStringAsync(Ct));
    }

    [Fact]
    public async Task RebuildRoute_WithoutAGraphStore_AnswersConflict()
    {
        var embeddings = new CountingEmbeddingGenerator();
        await using var factory = new CoreApiFactory
        {
            TestServiceConfiguration = services =>
            {
                services.Replace(ServiceDescriptor.Singleton<IEmbeddingGenerator<string, Embedding<float>>>(embeddings));
                services.Replace(ServiceDescriptor.Singleton<IGraphDocumentStore>(new NullGraphDocumentStore()));
                services.RemoveAll<IEntityExtractor>();
                services.AddSingleton<IEntityExtractor>(new SwitchableExtractor());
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
        var document = await factory.Services.GetRequiredService<IRagManagementService>().AddDocumentAsync(
            created.RootElement.GetProperty("id").GetGuid(),
            tenant.TenantId,
            new SaveRagDocumentCommand("Handbook", "Policies", [], 3, "handbook.txt", "text/plain", "Refunds take five days."),
            Ct);

        using var response = await tenant.Client.PostAsync($"/api/admin/rag/documents/{document.Id}/rebuild-graph", content: null, Ct);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Contains("rag_graph_store_unavailable", await response.Content.ReadAsStringAsync(Ct));
    }

    [Fact]
    public async Task RebuildRoute_NeedsAnAuthenticatedAdministrator()
    {
        await using var factory = new CoreApiFactory();
        using var anonymous = factory.CreateClient();

        using var response = await anonymous.PostAsync($"/api/admin/rag/documents/{Guid.NewGuid()}/rebuild-graph", content: null, Ct);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    private static async Task<JsonElement> ReadDocumentAsync(CoreApiTestTenant tenant, Guid collectionId, Guid documentId)
    {
        using var list = await tenant.Client.GetAsync($"/api/admin/rag/collections/{collectionId}/documents", Ct);
        list.EnsureSuccessStatusCode();
        using var body = JsonDocument.Parse(await list.Content.ReadAsStringAsync(Ct));
        return body.RootElement.EnumerateArray().Single(item => item.GetProperty("id").GetGuid() == documentId).Clone();
    }

    private sealed class SwitchableExtractor : IEntityExtractor
    {
        private TaskCompletionSource? _gate;

        public string Name => "SwitchableExtractor";
        public bool Fail { get; set; }

        public TaskCompletionSource BlockNextCalls()
            => _gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<IReadOnlyList<GraphEntity>> ExtractAsync(string content, CancellationToken cancellationToken = default)
        {
            if (_gate is { } gate)
            {
                await gate.Task.WaitAsync(cancellationToken);
            }

            if (Fail)
            {
                throw new InvalidOperationException("extractor unavailable");
            }

            return [new GraphEntity("entity-refunds", "Refunds", "topic", "refunds")];
        }
    }

    private sealed class CountingEmbeddingGenerator : IEmbeddingGenerator<string, Embedding<float>>
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);
        public EmbeddingGeneratorMetadata Metadata { get; } = new("counting");

        public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
            IEnumerable<string> values,
            EmbeddingGenerationOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _calls);
            return Task.FromResult(new GeneratedEmbeddings<Embedding<float>>(
                values.Select(_ => new Embedding<float>(new float[] { 1f, 0f, 0f }))));
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}
