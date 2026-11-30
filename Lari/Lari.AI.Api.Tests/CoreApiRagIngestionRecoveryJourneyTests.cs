using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Runtime.Retrieval.Application;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Lari.AI.Api.Tests;

/// <summary>Ingestion recovery through the host: the recovery worker is registered and the retry route re-indexes a failed document.</summary>
public sealed class CoreApiRagIngestionRecoveryJourneyTests
{
    [Fact]
    public async Task RetryRouteRequeuesAFailedDocumentAndTheWorkerIndexesIt()
    {
        await using var factory = new CoreApiFactory
        {
            TestServiceConfiguration = services =>
                services.Replace(ServiceDescriptor.Singleton<IEmbeddingGenerator<string, Embedding<float>>>(
                    new FixedEmbeddingGenerator()))
        };
        await using var tenantA = await CoreApiTestTenant.CreateAsync(factory);
        await using var tenantB = await CoreApiTestTenant.CreateAdditionalAsync(factory, tenantA);
        var cancellationToken = TestContext.Current.CancellationToken;
        using var enable = await tenantA.Client.PutAsJsonAsync(
            "/api/admin/modules/in-memory-vector", new { isEnabled = true }, cancellationToken);
        Assert.Equal(HttpStatusCode.OK, enable.StatusCode);
        using var enableB = await tenantB.Client.PutAsJsonAsync(
            "/api/admin/modules/in-memory-vector", new { isEnabled = true }, cancellationToken);
        Assert.Equal(HttpStatusCode.OK, enableB.StatusCode);
        using var create = await tenantA.Client.PostAsJsonAsync(
            "/api/admin/rag/collections",
            new { name = $"recovery-{Guid.NewGuid():N}", description = "d", embeddingDimensions = 3, isEnabled = true, embeddingModel = "model-a" },
            cancellationToken);
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        using var created = JsonDocument.Parse(await create.Content.ReadAsStringAsync(cancellationToken));
        var collectionId = created.RootElement.GetProperty("id").GetGuid();

        var catalog = factory.Services.GetRequiredService<IRagCatalogStore>();
        var now = DateTimeOffset.UtcNow;
        var failed = new RagDocumentRecord(
            Guid.CreateVersion7(), tenantA.TenantId, collectionId, "Doc", string.Empty, [], 3, "doc.txt", "text/plain",
            "Refunds are processed within five business days.", RagDocumentStatus.Failed, [], "old error", now, now)
        {
            Attempt = 3
        };
        await catalog.UpsertDocumentAsync(failed, cancellationToken);

        using var notFailed = await tenantA.Client.PostAsync(
            $"/api/admin/rag/documents/{Guid.NewGuid()}/retry", content: null, cancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, notFailed.StatusCode);

        // Another tenant's document looks unknown.
        using var otherTenant = await tenantB.Client.PostAsync(
            $"/api/admin/rag/documents/{failed.Id}/retry", content: null, cancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, otherTenant.StatusCode);
        Assert.Equal(RagDocumentStatus.Failed, (await catalog.GetDocumentAsync(failed.Id, tenantA.TenantId, cancellationToken))!.Status);

        using var retry = await tenantA.Client.PostAsync(
            $"/api/admin/rag/documents/{failed.Id}/retry", content: null, cancellationToken);
        Assert.Equal(HttpStatusCode.Accepted, retry.StatusCode);
        var queued = (await catalog.GetDocumentAsync(failed.Id, tenantA.TenantId, cancellationToken))!;
        // The retry route signals the real ingestion worker, which may index the document before this read.
        Assert.Contains(queued.Status, new[] { RagDocumentStatus.Processing, RagDocumentStatus.Ready });
        Assert.Null(queued.Error);

        var worker = factory.Services.GetServices<IHostedService>().OfType<RagIngestionWorker>().Single();
        await worker.RunPassAsync(cancellationToken);

        // The background worker may hold the claim when the manual pass runs, so wait for the document to become ready.
        var indexed = (await catalog.GetDocumentAsync(failed.Id, tenantA.TenantId, cancellationToken))!;
        for (var attempt = 0; attempt < 100 && indexed.Status != RagDocumentStatus.Ready; attempt++)
        {
            await Task.Delay(100, cancellationToken);
            indexed = (await catalog.GetDocumentAsync(failed.Id, tenantA.TenantId, cancellationToken))!;
        }

        Assert.Equal(RagDocumentStatus.Ready, indexed.Status);
        Assert.NotEmpty(indexed.ChunkIds);

        using var alreadyReady = await tenantA.Client.PostAsync(
            $"/api/admin/rag/documents/{failed.Id}/retry", content: null, cancellationToken);
        Assert.Equal(HttpStatusCode.Conflict, alreadyReady.StatusCode);
        Assert.Contains("rag_document_not_failed", await alreadyReady.Content.ReadAsStringAsync(cancellationToken));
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
