using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace Lari.AI.Api.Tests;

public sealed class CoreApiRagEmbeddingChangeJourneyTests
{
    [Fact]
    public async Task ChangingTheEmbeddingModelOfACollectionWithDocuments_AnswersConflictWithAStableCode()
    {
        await using var factory = new CoreApiFactory
        {
            TestServiceConfiguration = services =>
                services.Replace(ServiceDescriptor.Singleton<IEmbeddingGenerator<string, Embedding<float>>>(
                    new FixedEmbeddingGenerator()))
        };
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        var cancellationToken = TestContext.Current.CancellationToken;
        using var enable = await tenant.Client.PutAsJsonAsync(
            "/api/admin/modules/in-memory-vector", new { isEnabled = true }, cancellationToken);
        Assert.Equal(HttpStatusCode.OK, enable.StatusCode);

        using var create = await tenant.Client.PostAsJsonAsync(
            "/api/admin/rag/collections",
            new { name = $"conflict-{Guid.NewGuid():N}", description = "d", embeddingDimensions = 3, isEnabled = true, embeddingModel = "model-a" },
            cancellationToken);
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        using var created = JsonDocument.Parse(await create.Content.ReadAsStringAsync(cancellationToken));
        var id = created.RootElement.GetProperty("id").GetGuid();

        using var emptyChange = await tenant.Client.PutAsJsonAsync(
            $"/api/admin/rag/collections/{id}",
            new { name = "renamed", description = "d", embeddingDimensions = 3, isEnabled = true, embeddingModel = "model-b" },
            cancellationToken);
        Assert.Equal(HttpStatusCode.OK, emptyChange.StatusCode);

        using var addDocument = await tenant.Client.PostAsJsonAsync(
            $"/api/admin/rag/collections/{id}/documents",
            new { title = "Doc", description = "d", tags = Array.Empty<string>(), importance = 3, fileName = "doc.md", contentType = "text/markdown", content = "some content" },
            cancellationToken);
        Assert.Equal(HttpStatusCode.Created, addDocument.StatusCode);

        using var refused = await tenant.Client.PutAsJsonAsync(
            $"/api/admin/rag/collections/{id}",
            new { name = "renamed", description = "d", embeddingDimensions = 3, isEnabled = true, embeddingModel = "model-c" },
            cancellationToken);

        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        using var body = JsonDocument.Parse(await refused.Content.ReadAsStringAsync(cancellationToken));
        Assert.Equal("rag_embedding_change_refused", body.RootElement.GetProperty("code").GetString());
        Assert.Contains("re-index", body.RootElement.GetProperty("message").GetString());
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
