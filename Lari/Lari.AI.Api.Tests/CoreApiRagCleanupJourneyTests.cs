using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Runtime.Retrieval.Application;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Lari.AI.Api.Tests;

public sealed class CoreApiRagCleanupJourneyTests
{
    [Fact]
    public async Task DeletingACollectionWhileTheVectorBackendFails_AnswersSuccessAndTheReconcilerDrainsTheCleanup()
    {
        var vectors = new SwitchableDeleteVectorStore();
        await using var factory = new CoreApiFactory
        {
            TestServiceConfiguration = services =>
                services.Replace(ServiceDescriptor.Singleton<IVectorStoreResolver>(new FixedVectorStoreResolver(vectors)))
        };
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        var cancellationToken = TestContext.Current.CancellationToken;
        using var enable = await tenant.Client.PutAsJsonAsync(
            "/api/admin/modules/in-memory-vector", new { isEnabled = true }, cancellationToken);
        Assert.Equal(HttpStatusCode.OK, enable.StatusCode);

        using var create = await tenant.Client.PostAsJsonAsync(
            "/api/admin/rag/collections",
            new { name = $"cleanup-{Guid.NewGuid():N}", description = "d", embeddingDimensions = 3, isEnabled = true },
            cancellationToken);
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        using var created = JsonDocument.Parse(await create.Content.ReadAsStringAsync(cancellationToken));
        var id = created.RootElement.GetProperty("id").GetGuid();
        var vectorStoreName = Assert.Single(vectors.CreatedCollectionNames);

        vectors.FailDelete = true;
        using var delete = await tenant.Client.DeleteAsync($"/api/admin/rag/collections/{id}", cancellationToken);
        Assert.True(delete.IsSuccessStatusCode, $"Delete answered {(int)delete.StatusCode}.");
        using var listed = await tenant.Client.GetAsync("/api/admin/rag/collections", cancellationToken);
        Assert.DoesNotContain(id.ToString(), await listed.Content.ReadAsStringAsync(cancellationToken));

        var cleanupStore = factory.Services.GetRequiredService<IRagCleanupStore>();
        var pending = Assert.Single(await cleanupStore.ListAsync(tenant.TenantId, 10, cancellationToken));
        Assert.Equal(RagCleanupTaskKind.CollectionDelete, pending.Kind);
        Assert.Empty(vectors.DeletedCollectionNames);

        vectors.FailDelete = false;
        var reconciler = factory.Services.GetServices<IHostedService>().OfType<RagDeletionReconciler>().Single();
        await reconciler.ReconcileAsync(cancellationToken);

        Assert.Equal([vectorStoreName], vectors.DeletedCollectionNames);
        Assert.Empty(await cleanupStore.ListAsync(tenant.TenantId, 10, cancellationToken));
    }

    private sealed class FixedVectorStoreResolver(IVectorStore store) : IVectorStoreResolver
    {
        public ValueTask<IVectorStore> ResolveAsync(
            string tenantId,
            string capability,
            CancellationToken cancellationToken = default)
            => ValueTask.FromResult(store);
    }

    private sealed class SwitchableDeleteVectorStore : IVectorStore
    {
        public Task<IReadOnlyList<VectorPoint>> GetPointsAsync(string collectionName, IReadOnlyList<string> ids, bool includeVectors, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<VectorCollectionInfo?> GetCollectionInfoAsync(string collectionName, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public bool FailDelete { get; set; }
        public List<string> CreatedCollectionNames { get; } = [];
        public List<string> DeletedCollectionNames { get; } = [];

        public Task UpsertAsync(string collectionName, IEnumerable<VectorRecord> records, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task<IReadOnlyList<VectorSearchResult>> SearchAsync(string collectionName, VectorSearchParams searchParams, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<VectorSearchResult>>([]);

        public Task DeleteAsync(string collectionName, string id, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task DeleteByFilterAsync(string collectionName, IDictionary<string, object> filter, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task CreateCollectionAsync(string collectionName, int dimensions, VectorDistance distance = VectorDistance.Cosine, CancellationToken cancellationToken = default)
        {
            CreatedCollectionNames.Add(collectionName);
            return Task.CompletedTask;
        }

        public Task DeleteCollectionAsync(string collectionName, CancellationToken cancellationToken = default)
        {
            if (FailDelete)
            {
                throw new InvalidOperationException("Simulated vector backend failure.");
            }

            DeletedCollectionNames.Add(collectionName);
            return Task.CompletedTask;
        }
    }
}
