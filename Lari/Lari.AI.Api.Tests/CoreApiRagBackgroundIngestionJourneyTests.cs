using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace Lari.AI.Api.Tests;

/// <summary>Background ingestion through the host with <c>Rag:Ingestion:Background</c> on and off.</summary>
public sealed class CoreApiRagBackgroundIngestionJourneyTests
{
    [Fact]
    public async Task WithBackgroundIngestionOn_UploadsAnswerAcceptedTheWorkerIndexesThemAndTenantsStayIsolated()
    {
        await using var factory = CreateFactory(background: true);
        await using var tenantA = await CoreApiTestTenant.CreateAsync(factory);
        await using var tenantB = await CoreApiTestTenant.CreateAdditionalAsync(factory, tenantA);
        var cancellationToken = TestContext.Current.CancellationToken;
        var collectionId = await CreateCollectionAsync(tenantA.Client, cancellationToken);

        using var upload = await tenantA.Client.PostAsync(
            $"/api/admin/rag/collections/{collectionId}/documents/upload",
            Form("Refunds are processed within five business days.", ("title", "Refunds")),
            cancellationToken);

        Assert.Equal(HttpStatusCode.Accepted, upload.StatusCode);
        using var accepted = JsonDocument.Parse(await upload.Content.ReadAsStringAsync(cancellationToken));
        var documentId = accepted.RootElement.GetProperty("id").GetGuid();
        Assert.Equal("Processing", accepted.RootElement.GetProperty("status").GetString());
        Assert.Equal(0, accepted.RootElement.GetProperty("chunkCount").GetInt32());

        // The upload woke the in-process worker: the document becomes Ready without waiting for the 15 s poll.
        var ready = await WaitForStatusAsync(tenantA.Client, collectionId, documentId, "Ready", cancellationToken);
        Assert.True(ready.GetProperty("chunkCount").GetInt32() > 0);
        Assert.Equal(ready.GetProperty("chunkCount").GetInt32(), ready.GetProperty("chunksTotal").GetInt32());
        Assert.Equal(ready.GetProperty("chunksTotal").GetInt32(), ready.GetProperty("chunksDone").GetInt32());

        // Text documents are queued too.
        using var text = await tenantA.Client.PostAsJsonAsync(
            $"/api/admin/rag/collections/{collectionId}/documents",
            new { title = "Text", importance = 3, content = "Shipping takes two days." },
            cancellationToken);
        Assert.Equal(HttpStatusCode.Accepted, text.StatusCode);

        // Tenant B never sees tenant A's collection or documents.
        using var other = await tenantB.Client.GetAsync(
            $"/api/admin/rag/collections/{collectionId}/documents", cancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, other.StatusCode);
    }

    [Fact]
    public async Task WithBackgroundIngestionOn_AMalformedFileOfABatchImportStillAnswersBadRequestAndGoodFilesAnswerAccepted()
    {
        await using var factory = CreateFactory(background: true);
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        var cancellationToken = TestContext.Current.CancellationToken;
        var collectionId = await CreateCollectionAsync(tenant.Client, cancellationToken);

        using var malformed = new MultipartFormDataContent
        {
            { new ByteArrayContent("this is not a zip archive"u8.ToArray()), "files", "broken.docx" }
        };
        using var rejected = await tenant.Client.PostAsync(
            $"/api/admin/rag/collections/{collectionId}/import", malformed, cancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        Assert.Contains("document_malformed", await rejected.Content.ReadAsStringAsync(cancellationToken));

        using var good = new MultipartFormDataContent
        {
            { new ByteArrayContent("First document."u8.ToArray()), "files", "a.txt" },
            { new ByteArrayContent("Second document."u8.ToArray()), "files", "b.txt" }
        };
        using var accepted = await tenant.Client.PostAsync(
            $"/api/admin/rag/collections/{collectionId}/import", good, cancellationToken);
        Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
        using var results = JsonDocument.Parse(await accepted.Content.ReadAsStringAsync(cancellationToken));
        Assert.Equal(2, results.RootElement.GetArrayLength());
        foreach (var result in results.RootElement.EnumerateArray())
        {
            Assert.True(result.GetProperty("succeeded").GetBoolean());
            Assert.NotEqual(Guid.Empty, result.GetProperty("documentId").GetGuid());
            Assert.Equal("Processing", result.GetProperty("status").GetString());
        }
    }

    [Fact]
    public async Task WithBackgroundIngestionOff_AnUploadStillAnswersCreatedWithAReadyDocument()
    {
        await using var factory = CreateFactory(background: false);
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        var cancellationToken = TestContext.Current.CancellationToken;
        var collectionId = await CreateCollectionAsync(tenant.Client, cancellationToken);

        using var upload = await tenant.Client.PostAsync(
            $"/api/admin/rag/collections/{collectionId}/documents/upload",
            Form("Refunds are processed within five business days.", ("title", "Refunds")),
            cancellationToken);

        Assert.Equal(HttpStatusCode.Created, upload.StatusCode);
        using var body = JsonDocument.Parse(await upload.Content.ReadAsStringAsync(cancellationToken));
        Assert.Equal("Ready", body.RootElement.GetProperty("status").GetString());
        Assert.True(body.RootElement.GetProperty("chunkCount").GetInt32() > 0);
    }

    [Fact]
    public async Task APerEmbeddingTokenBudget_RefusesTheIngestingRoutesWith402AndTheClearMessage_NotWithA500()
    {
        await using var factory = CreateFactory(background: false);
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        var cancellationToken = TestContext.Current.CancellationToken;
        var collectionId = await CreateCollectionAsync(tenant.Client, cancellationToken);
        using var budget = await tenant.Client.PostAsJsonAsync(
            "/api/admin/budgets",
            new
            {
                limitType = "Tokens",
                limit = 1_000_000,
                maxTokensTotal = 1_000_000,
                maxTokensPerEmbedding = 10,
                period = "Daily",
                alertThreshold = 0.9m,
                isActive = true,
                currency = "USD"
            },
            cancellationToken);
        Assert.Equal(HttpStatusCode.Created, budget.StatusCode);
        var big = string.Concat(Enumerable.Repeat("Refunds are processed within five business days. ", 20));

        using var upload = await tenant.Client.PostAsync(
            $"/api/admin/rag/collections/{collectionId}/documents/upload",
            Form(big, ("title", "Big")),
            cancellationToken);
        using var text = await tenant.Client.PostAsJsonAsync(
            $"/api/admin/rag/collections/{collectionId}/documents",
            new { title = "Big text", importance = 3, content = big },
            cancellationToken);

        foreach (var response in new[] { upload, text })
        {
            Assert.Equal(HttpStatusCode.PaymentRequired, response.StatusCode);
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            using var problem = JsonDocument.Parse(body);
            var detail = problem.RootElement.GetProperty("detail").GetString();
            // The response carries the fixed safe detail; the real limit and amounts stay in the logs.
            Assert.Equal("The budget for this request is exhausted.", detail);
            Assert.DoesNotContain("Per-embedding", body);
            Assert.Equal("budget_exceeded", problem.RootElement.GetProperty("code").GetString());
            Assert.DoesNotContain("   at ", body);
        }
    }

    private static CoreApiFactory CreateFactory(bool background)
        => new()
        {
            Settings = new Dictionary<string, string?> { ["Rag:Ingestion:Background"] = background ? "true" : "false" },
            TestServiceConfiguration = services =>
                services.Replace(ServiceDescriptor.Singleton<IEmbeddingGenerator<string, Embedding<float>>>(
                    new FixedEmbeddingGenerator()))
        };

    private static async Task<Guid> CreateCollectionAsync(HttpClient client, CancellationToken cancellationToken)
    {
        using var enable = await client.PutAsJsonAsync(
            "/api/admin/modules/in-memory-vector", new { isEnabled = true }, cancellationToken);
        Assert.Equal(HttpStatusCode.OK, enable.StatusCode);
        using var create = await client.PostAsJsonAsync(
            "/api/admin/rag/collections",
            new { name = $"background-{Guid.NewGuid():N}", description = "d", embeddingDimensions = 3, isEnabled = true, embeddingModel = "model-a" },
            cancellationToken);
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        using var created = JsonDocument.Parse(await create.Content.ReadAsStringAsync(cancellationToken));
        return created.RootElement.GetProperty("id").GetGuid();
    }

    private static MultipartFormDataContent Form(string text, params (string Name, string Value)[] fields)
    {
        var form = new MultipartFormDataContent { { new ByteArrayContent(System.Text.Encoding.UTF8.GetBytes(text)), "file", "notes.txt" } };
        foreach (var (name, value) in fields)
        {
            form.Add(new StringContent(value), name);
        }

        return form;
    }

    private static async Task<JsonElement> WaitForStatusAsync(
        HttpClient client, Guid collectionId, Guid documentId, string status, CancellationToken cancellationToken)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(20);
        while (true)
        {
            using var list = await client.GetAsync($"/api/admin/rag/collections/{collectionId}/documents", cancellationToken);
            Assert.Equal(HttpStatusCode.OK, list.StatusCode);
            var documents = JsonDocument.Parse(await list.Content.ReadAsStringAsync(cancellationToken)).RootElement;
            var document = documents.EnumerateArray().Single(candidate => candidate.GetProperty("id").GetGuid() == documentId);
            if (document.GetProperty("status").GetString() == status || DateTimeOffset.UtcNow > deadline)
            {
                Assert.Equal(status, document.GetProperty("status").GetString());
                return document.Clone();
            }

            await Task.Delay(50, cancellationToken);
        }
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
