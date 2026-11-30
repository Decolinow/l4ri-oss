using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace Lari.AI.Api.Tests;

/// <summary>Policy chunking through the host: a policy's chunking is the ingestion default of preview and upload.</summary>
public sealed class CoreApiRagPolicyChunkingJourneyTests
{
    [Fact]
    public async Task PreviewAndUploadWithAPolicy_UsePolicyChunkingAndAMismatchedPolicyIsRefused()
    {
        var workingDirectory = Path.Combine(
            Path.GetTempPath(), "l4ri-policy-chunking-journey", Guid.NewGuid().ToString("N"));
        try
        {
            await using var factory = new CoreApiFactory
            {
                Settings = new Dictionary<string, string?> { ["Agent:WorkingDirectory"] = workingDirectory },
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
                new { name = $"policy-{Guid.NewGuid():N}", description = "d", embeddingDimensions = 3, isEnabled = true, embeddingModel = "model-a" },
                cancellationToken);
            Assert.Equal(HttpStatusCode.Created, create.StatusCode);
            using var created = JsonDocument.Parse(await create.Content.ReadAsStringAsync(cancellationToken));
            var collectionId = created.RootElement.GetProperty("id").GetGuid();

            var small = await CreatePolicyAsync(tenant.Client, "small", 20, cancellationToken);
            var smaller = await CreatePolicyAsync(tenant.Client, "smaller", 10, cancellationToken);
            var text = string.Join(
                "\n\n",
                Enumerable.Range(0, 40).Select(index => $"Paragraph {index} talks about refunds and delivery windows."));
            var bytes = System.Text.Encoding.UTF8.GetBytes(text);

            using var withoutPolicy = await tenant.Client.PostAsync(
                $"/api/admin/rag/collections/{collectionId}/documents/preview",
                Form(bytes, ("maxTokensPerChunk", "500")),
                cancellationToken);
            Assert.Equal(HttpStatusCode.OK, withoutPolicy.StatusCode);
            var defaultChunkCount = await ReadIntAsync(withoutPolicy, "chunkCount", cancellationToken);

            using var preview = await tenant.Client.PostAsync(
                $"/api/admin/rag/collections/{collectionId}/documents/preview",
                Form(bytes, ("policyId", small.ToString())),
                cancellationToken);
            Assert.Equal(HttpStatusCode.OK, preview.StatusCode);
            using var previewBody = JsonDocument.Parse(await preview.Content.ReadAsStringAsync(cancellationToken));
            var previewId = previewBody.RootElement.GetProperty("previewId").GetGuid();
            var policyChunkCount = previewBody.RootElement.GetProperty("chunkCount").GetInt32();
            Assert.True(policyChunkCount > defaultChunkCount, $"{policyChunkCount} chunks with the policy, {defaultChunkCount} without.");

            using var mismatched = await tenant.Client.PostAsync(
                $"/api/admin/rag/collections/{collectionId}/documents/upload",
                Form(bytes, ("title", "t"), ("previewId", previewId.ToString()), ("policyId", smaller.ToString())),
                cancellationToken);
            Assert.Equal(HttpStatusCode.Conflict, mismatched.StatusCode);
            Assert.Contains("PreviewMismatch", await mismatched.Content.ReadAsStringAsync(cancellationToken));

            // A preview is single-use even when it fails, so the confirming upload needs a fresh one.
            using var secondPreview = await tenant.Client.PostAsync(
                $"/api/admin/rag/collections/{collectionId}/documents/preview",
                Form(bytes, ("policyId", small.ToString())),
                cancellationToken);
            using var secondPreviewBody = JsonDocument.Parse(await secondPreview.Content.ReadAsStringAsync(cancellationToken));
            var secondPreviewId = secondPreviewBody.RootElement.GetProperty("previewId").GetGuid();

            using var confirmed = await tenant.Client.PostAsync(
                $"/api/admin/rag/collections/{collectionId}/documents/upload",
                Form(bytes, ("title", "t"), ("previewId", secondPreviewId.ToString()), ("policyId", small.ToString())),
                cancellationToken);
            Assert.Equal(HttpStatusCode.Created, confirmed.StatusCode);
            Assert.Equal(policyChunkCount, await ReadIntAsync(confirmed, "chunkCount", cancellationToken));

            // The same bytes again are the same document: the upload answers 409 naming the existing document and indexes nothing.
            using var confirmedBody = JsonDocument.Parse(await confirmed.Content.ReadAsStringAsync(cancellationToken));
            var existingId = confirmedBody.RootElement.GetProperty("id").GetGuid();
            using var duplicate = await tenant.Client.PostAsync(
                $"/api/admin/rag/collections/{collectionId}/documents/upload",
                Form(bytes, ("title", "again"), ("policyId", small.ToString())),
                cancellationToken);
            Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);
            using var duplicateBody = JsonDocument.Parse(await duplicate.Content.ReadAsStringAsync(cancellationToken));
            Assert.Equal("rag_document_duplicate", duplicateBody.RootElement.GetProperty("code").GetString());
            Assert.Equal(existingId, duplicateBody.RootElement.GetProperty("existingDocumentId").GetGuid());
            Assert.Equal("t", duplicateBody.RootElement.GetProperty("existingTitle").GetString());

            // `replace=true` updates that document in place (same id, the new title).
            using var replaced = await tenant.Client.PostAsync(
                $"/api/admin/rag/collections/{collectionId}/documents/upload?replace=true",
                Form(bytes, ("title", "again"), ("policyId", small.ToString())),
                cancellationToken);
            Assert.Equal(HttpStatusCode.OK, replaced.StatusCode);
            using var replacedBody = JsonDocument.Parse(await replaced.Content.ReadAsStringAsync(cancellationToken));
            Assert.True(replacedBody.RootElement.GetProperty("replaced").GetBoolean());
            Assert.Equal(existingId, replacedBody.RootElement.GetProperty("id").GetGuid());
            Assert.Equal("again", replacedBody.RootElement.GetProperty("title").GetString());

            using var directUpload = await tenant.Client.PostAsync(
                $"/api/admin/rag/collections/{collectionId}/documents/upload",
                Form(System.Text.Encoding.UTF8.GetBytes(text + " One more paragraph about returns."), ("title", "direct"), ("policyId", small.ToString())),
                cancellationToken);
            Assert.Equal(HttpStatusCode.Created, directUpload.StatusCode);
            Assert.True(await ReadIntAsync(directUpload, "chunkCount", cancellationToken) > defaultChunkCount);

            using var unknownPolicy = await tenant.Client.PostAsync(
                $"/api/admin/rag/collections/{collectionId}/documents/upload",
                Form(bytes, ("title", "x"), ("policyId", Guid.NewGuid().ToString())),
                cancellationToken);
            Assert.Equal(HttpStatusCode.NotFound, unknownPolicy.StatusCode);

            using var documents = await tenant.Client.GetAsync(
                $"/api/admin/rag/collections/{collectionId}/documents", cancellationToken);
            using var list = JsonDocument.Parse(await documents.Content.ReadAsStringAsync(cancellationToken));
            Assert.Equal(2, list.RootElement.GetArrayLength());
        }
        finally
        {
            if (Directory.Exists(workingDirectory))
            {
                Directory.Delete(workingDirectory, recursive: true);
            }
        }
    }

    private static MultipartFormDataContent Form(byte[] bytes, params (string Name, string Value)[] fields)
    {
        var form = new MultipartFormDataContent { { new ByteArrayContent(bytes), "file", "notes.txt" } };
        foreach (var (name, value) in fields)
        {
            form.Add(new StringContent(value), name);
        }

        return form;
    }

    private static async Task<Guid> CreatePolicyAsync(
        HttpClient client, string name, int maxTokens, CancellationToken cancellationToken)
    {
        using var response = await client.PostAsJsonAsync(
            "/api/admin/rag/policies",
            new
            {
                name = $"{name}-{Guid.NewGuid():N}",
                chunking = new { strategy = "MarkdownAware", maxTokensPerChunk = maxTokens, overlapTokens = 0, semanticBreakpointPercentile = 0.85 }
            },
            cancellationToken);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
        return body.RootElement.GetProperty("id").GetGuid();
    }

    private static async Task<int> ReadIntAsync(HttpResponseMessage response, string property, CancellationToken cancellationToken)
    {
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
        return body.RootElement.GetProperty(property).GetInt32();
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
