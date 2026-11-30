using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace Lari.AI.Api.Tests;

public sealed class CoreApiMalformedDocumentJourneyTests
{
    [Theory]
    [InlineData("zipbomb.docx", "bomb")]
    [InlineData("broken.docx", "notzip")]
    [InlineData("broken.xlsx", "emptyzip")]
    public async Task MalformedOfficeFile_AnswersBadRequestWithAStableCodeOnEveryIngestionRoute(
        string fileName, string kind)
    {
        var workingDirectory = Path.Combine(
            Path.GetTempPath(), "l4ri-malformed-document-journey", Guid.NewGuid().ToString("N"));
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
                new { name = $"malformed-{Guid.NewGuid():N}", description = "d", embeddingDimensions = 3, isEnabled = true, embeddingModel = "model-a" },
                cancellationToken);
            Assert.Equal(HttpStatusCode.Created, create.StatusCode);
            using var created = JsonDocument.Parse(await create.Content.ReadAsStringAsync(cancellationToken));
            var id = created.RootElement.GetProperty("id").GetGuid();
            var bytes = CreateBytes(kind);

            foreach (var route in new[]
            {
                "/api/FileUpload/parse",
                $"/api/admin/rag/collections/{id}/documents/upload",
                $"/api/admin/rag/collections/{id}/documents/preview",
                $"/api/admin/rag/collections/{id}/import"
            })
            {
                using var multipart = new MultipartFormDataContent();
                using var content = new ByteArrayContent(bytes);
                content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
                multipart.Add(content, route.EndsWith("/import", StringComparison.Ordinal) ? "files" : "file", fileName);
                if (route.EndsWith("/upload", StringComparison.Ordinal))
                {
                    multipart.Add(new StringContent("Malformed"), "title");
                }

                using var response = await tenant.Client.PostAsync(route, multipart, cancellationToken);

                Assert.True(HttpStatusCode.BadRequest == response.StatusCode, $"{route} answered {(int)response.StatusCode}");
                using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
                Assert.Equal("document_malformed", body.RootElement.GetProperty("code").GetString());
            }

            using var documents = await tenant.Client.GetAsync(
                $"/api/admin/rag/collections/{id}/documents", cancellationToken);
            Assert.Equal(HttpStatusCode.OK, documents.StatusCode);
            using var list = JsonDocument.Parse(await documents.Content.ReadAsStringAsync(cancellationToken));
            Assert.Equal(0, list.RootElement.GetArrayLength());
        }
        finally
        {
            if (Directory.Exists(workingDirectory))
            {
                Directory.Delete(workingDirectory, recursive: true);
            }
        }
    }

    private static byte[] CreateBytes(string kind)
    {
        switch (kind)
        {
            case "notzip":
                return "this is not a zip archive"u8.ToArray();
            case "emptyzip":
            {
                using var empty = new MemoryStream();
                using (var archive = new ZipArchive(empty, ZipArchiveMode.Create, leaveOpen: true))
                {
                    using var writer = new StreamWriter(archive.CreateEntry("readme.txt").Open());
                    writer.Write("no workbook parts");
                }

                return empty.ToArray();
            }
            default:
            {
                using var stream = new MemoryStream();
                using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
                {
                    using var entry = archive.CreateEntry("bomb.xml", CompressionLevel.SmallestSize).Open();
                    entry.Write(new byte[10_000_000]);
                }

                return stream.ToArray();
            }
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
