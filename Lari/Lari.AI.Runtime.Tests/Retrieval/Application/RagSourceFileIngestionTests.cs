using System.Text;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Documents.Chunking;
using Lari.AI.Runtime.Retrieval.Application;
using Lari.AI.Runtime.Retrieval.Infrastructure.InMemory;
using Lari.AI.Runtime.Tests.Retrieval.Domain;
using Xunit;

namespace Lari.AI.Runtime.Tests.Retrieval.Application;

/// <summary>The original file of a document: kept at ingestion, replaced with it and removed with it.</summary>
public sealed class RagSourceFileIngestionTests
{
    private const string Tenant = "tenant-a";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class FakeSourceFiles : IRagSourceFileStore
    {
        public Dictionary<RagSourceFileKey, byte[]> Files { get; } = [];
        public bool FailSaves { get; set; }
        public bool FailDeletes { get; set; }

        public async Task SaveAsync(RagSourceFileKey key, Stream content, long sizeBytes, string contentType, CancellationToken cancellationToken = default)
        {
            if (FailSaves) throw new IOException("storage is down");
            using var buffer = new MemoryStream();
            await content.CopyToAsync(buffer, cancellationToken);
            Files[key] = buffer.ToArray();
        }

        public Task<Stream?> OpenReadAsync(RagSourceFileKey key, CancellationToken cancellationToken = default)
            => Task.FromResult<Stream?>(Files.TryGetValue(key, out var bytes) ? new MemoryStream(bytes) : null);

        public Task DeleteAsync(RagSourceFileKey key, CancellationToken cancellationToken = default)
        {
            if (FailDeletes) throw new IOException("storage is down");
            Files.Remove(key);
            return Task.CompletedTask;
        }
    }

    private sealed record Harness(
        DefaultRagManagementService Service,
        InMemoryRagCatalogStore Catalog,
        FakeSourceFiles Files,
        InMemoryRagSourceSettingsStore Settings,
        RagCollectionRecord Collection)
    {
        public async Task<bool> IsReferenceOnlyAsync(Guid documentId)
            => (await Settings.GetReferenceOnlyAsync(Tenant, [documentId], Ct)).Contains(documentId);
    }

    private static async Task<Harness> BuildAsync()
    {
        var catalog = new InMemoryRagCatalogStore();
        var vectors = new TestVectorStore();
        var files = new FakeSourceFiles();
        var settings = new InMemoryRagSourceSettingsStore();
        var service = new DefaultRagManagementService(
            catalog,
            vectors,
            new DefaultRagService(vectors, new CapturingEmbeddingGenerator()),
            new MarkdownAwareChunker(),
            defaultEmbeddingDimensions: 2,
            maxTokensPerChunk: 500,
            chunkerFactory: new DefaultChunkerFactory(),
            cleanupStore: new InMemoryRagCleanupStore(),
            sourceSettings: settings,
            sourceFiles: files);
        var collection = await service.CreateCollectionAsync(
            Tenant, new SaveRagCollectionCommand("Policies", "Company policies", 2), cancellationToken: Ct);
        return new Harness(service, catalog, files, settings, collection);
    }

    private static SaveRagDocumentCommand Command(string content, byte[]? file = null, RagSourceAccess? access = null)
        => new("Refunds", null, [], 3, "refunds.pdf", "application/pdf", content,
            Source: file is null ? null : new RagSourceUpload(() => new MemoryStream(file), file.Length, "refunds.pdf", "application/pdf"),
            SourceAccess: access);

    private static byte[] Bytes(string text) => Encoding.UTF8.GetBytes(text);

    [Fact]
    public async Task TheUploadedFileIsKeptUnderTheDocument_AndFollowsTheTenantByDefault()
    {
        var harness = await BuildAsync();

        var document = await harness.Service.AddDocumentAsync(
            harness.Collection.Id, Tenant, Command("Customers can request a refund.", Bytes("original bytes")), Ct);

        Assert.NotNull(document.SourceFile);
        Assert.Equal("refunds.pdf", document.SourceFile.FileName);
        var stored = Assert.Single(harness.Files.Files);
        Assert.Equal(new RagSourceFileKey(Tenant, harness.Collection.Id, document.Id, document.SourceFile.Revision), stored.Key);
        Assert.Equal(Bytes("original bytes"), stored.Value);
        Assert.False(await harness.IsReferenceOnlyAsync(document.Id));
    }

    [Fact]
    public async Task ATextDocumentHasNoFile_AndAReferenceOnlyChoiceIsSaved()
    {
        var harness = await BuildAsync();

        var document = await harness.Service.AddDocumentAsync(
            harness.Collection.Id, Tenant, Command("Pasted text.", access: RagSourceAccess.ReferenceOnly), Ct);

        Assert.Null(document.SourceFile);
        Assert.Empty(harness.Files.Files);
        Assert.True(await harness.IsReferenceOnlyAsync(document.Id));
    }

    [Fact]
    public async Task AStorageFailureStillIndexesTheDocument_WithoutAFile()
    {
        var harness = await BuildAsync();
        harness.Files.FailSaves = true;

        var document = await harness.Service.AddDocumentAsync(
            harness.Collection.Id, Tenant, Command("Customers can request a refund.", Bytes("x")), Ct);

        Assert.Equal(RagDocumentStatus.Ready, document.Status);
        Assert.Null(document.SourceFile);
    }

    [Fact]
    public async Task AMetadataUpdateKeepsTheFile_AndNewContentDropsOrReplacesIt()
    {
        var harness = await BuildAsync();
        var document = await harness.Service.AddDocumentAsync(
            harness.Collection.Id, Tenant, Command("First text.", Bytes("first"), RagSourceAccess.ReferenceOnly), Ct);

        var renamed = await harness.Service.UpdateDocumentAsync(
            document.Id, Tenant, Command("First text.") with { Title = "New title" }, Ct);
        Assert.Equal(document.SourceFile, renamed!.SourceFile);
        Assert.Single(harness.Files.Files);
        Assert.True(await harness.IsReferenceOnlyAsync(document.Id));

        var replaced = await harness.Service.UpdateDocumentAsync(
            document.Id, Tenant, Command("Second text.", Bytes("second")), Ct);
        Assert.NotEqual(document.SourceFile!.Revision, replaced!.SourceFile!.Revision);
        Assert.Equal(Bytes("second"), Assert.Single(harness.Files.Files).Value);

        // Text typed over the content no longer matches the file, so the file is not offered any more.
        var retyped = await harness.Service.UpdateDocumentAsync(document.Id, Tenant, Command("Third text."), Ct);
        Assert.Null(retyped!.SourceFile);
        Assert.Empty(harness.Files.Files);
    }

    [Fact]
    public async Task DeletingADocumentRemovesItsFile_AndAFailedDeleteIsKeptForRetry()
    {
        var harness = await BuildAsync();
        var document = await harness.Service.AddDocumentAsync(
            harness.Collection.Id, Tenant, Command("Text.", Bytes("x"), RagSourceAccess.ReferenceOnly), Ct);
        harness.Files.FailDeletes = true;

        await harness.Service.DeleteDocumentAsync(document.Id, Tenant, Ct);
        Assert.Equal(RagDocumentStatus.Deleting, (await harness.Catalog.GetDocumentAsync(document.Id, Tenant, Ct))!.Status);

        harness.Files.FailDeletes = false;
        await harness.Service.DeleteDocumentAsync(document.Id, Tenant, Ct);
        Assert.Null(await harness.Catalog.GetDocumentAsync(document.Id, Tenant, Ct));
        Assert.Empty(harness.Files.Files);
        Assert.False(await harness.IsReferenceOnlyAsync(document.Id));
    }

    [Fact]
    public async Task DeletingACollectionRemovesTheFilesOfItsDocuments()
    {
        var harness = await BuildAsync();
        await harness.Service.AddDocumentAsync(harness.Collection.Id, Tenant, Command("One.", Bytes("1")), Ct);
        await harness.Service.AddDocumentAsync(harness.Collection.Id, Tenant, Command("Two.", Bytes("2")), Ct);

        await harness.Service.DeleteCollectionAsync(harness.Collection.Id, Tenant, Ct);

        Assert.Empty(harness.Files.Files);
    }

    [Fact]
    public async Task ABatchImportKeepsEachFileWithItsChoice()
    {
        var harness = await BuildAsync();
        var import = new DefaultImportDocumentsService(harness.Service, []);

        var results = await import.ImportAsync(
            harness.Collection.Id,
            Tenant,
            [
                new RagImportItem("manual.pdf", "application/pdf", "Extracted manual text.", 3, ContentAlreadyExtracted: true,
                    Source: new RagSourceUpload(() => new MemoryStream(Bytes("pdf")), 3, "manual.pdf", "application/pdf"),
                    SourceAccess: RagSourceAccess.ReferenceOnly)
            ],
            new ChunkingOptions(),
            Ct);

        var id = Assert.Single(results).DocumentId!.Value;
        Assert.NotNull((await harness.Catalog.GetDocumentAsync(id, Tenant, Ct))!.SourceFile);
        Assert.True(await harness.IsReferenceOnlyAsync(id));
    }
}
