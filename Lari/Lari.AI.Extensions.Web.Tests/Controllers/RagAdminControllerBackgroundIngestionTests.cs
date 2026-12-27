using System.Security.Claims;
using System.Text.Json;
using Lari.AI.Api.Controllers;
using Lari.AI.Core.Documents.Ports;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Runtime.Retrieval.Application;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Controllers;

/// <summary><c>202 Accepted</c> for queued documents, <c>201</c>/<c>200</c> otherwise, and the progress fields.</summary>
public sealed class RagAdminControllerBackgroundIngestionTests
{
    private static readonly Guid CollectionId = Guid.NewGuid();
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly SaveRagDocumentRequest Request = new("Doc", null, [], 3, "doc.txt", "text/plain", "content");

    [Fact]
    public async Task AddTextDocument_WhenTheDocumentWasOnlyQueued_AnswersAcceptedWithTheProcessingStatus()
    {
        var management = ManagementReturning(Document(RagDocumentStatus.Processing));
        var controller = CreateController(management);

        var result = await controller.AddTextDocument(CollectionId, Request, Ct);

        var accepted = Assert.IsType<AcceptedResult>(result);
        var body = JsonSerializer.SerializeToElement(accepted.Value);
        Assert.Equal((int)RagDocumentStatus.Processing, body.GetProperty("Status").GetInt32());
        Assert.Equal(0, body.GetProperty("ChunkCount").GetInt32());
    }

    [Fact]
    public async Task AddTextDocument_WhenTheDocumentWasIndexed_StillAnswersCreated()
    {
        var controller = CreateController(ManagementReturning(Document(RagDocumentStatus.Ready)));

        var result = await controller.AddTextDocument(CollectionId, Request, Ct);

        Assert.IsType<CreatedAtActionResult>(result);
    }

    [Fact]
    public async Task AddTextDocumentAndUpload_WhenTheTextIsTooLarge_Answer413WithTheCode()
    {
        var management = new Mock<IRagManagementService>();
        management
            .Setup(service => service.AddDocumentAsync(
                It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<SaveRagDocumentCommand>(),
                It.IsAny<ChunkingOptions?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new RagDocumentTooLargeException("characters", 5_000_000, 4_000_000));
        var extractor = new Mock<IDocumentContentExtractor>();
        extractor
            .Setup(service => service.ExtractAsync(
                It.IsAny<string>(), It.IsAny<Stream>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Lari.AI.Core.Documents.Domain.DocumentContent("text"));
        var controller = CreateController(management.Object, extractor: extractor.Object);
        var bytes = new byte[] { 1, 2, 3 };
        var file = new FormFile(new MemoryStream(bytes), 0, bytes.Length, "file", "a.csv")
        {
            Headers = new HeaderDictionary(),
            ContentType = "text/csv"
        };

        var fromText = await controller.AddTextDocument(CollectionId, Request, Ct);
        var fromUpload = await controller.UploadDocument(
            CollectionId, new UploadRagDocumentRequest { File = file, Title = "t" }, Ct);

        foreach (var result in new[] { fromText, fromUpload })
        {
            var response = Assert.IsType<ObjectResult>(result);
            Assert.Equal(StatusCodes.Status413PayloadTooLarge, response.StatusCode);
            var body = JsonSerializer.SerializeToElement(response.Value);
            Assert.Equal("rag_document_too_large", body.GetProperty("code").GetString());
            Assert.Equal(4_000_000, body.GetProperty("limit").GetInt64());
        }
    }

    [Fact]
    public async Task UploadDocument_WhenTheDocumentWasOnlyQueued_AnswersAcceptedAndWhenIndexedAnswersCreated()
    {
        foreach (var (status, expected) in new[]
                 {
                     (RagDocumentStatus.Processing, typeof(AcceptedResult)),
                     (RagDocumentStatus.Ready, typeof(CreatedAtActionResult))
                 })
        {
            var extractor = new Mock<IDocumentContentExtractor>();
            extractor
                .Setup(service => service.ExtractAsync(
                    It.IsAny<string>(), It.IsAny<Stream>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new Lari.AI.Core.Documents.Domain.DocumentContent("text"));
            var controller = CreateController(ManagementReturning(Document(status)), extractor: extractor.Object);
            var bytes = new byte[] { 1, 2, 3 };
            var file = new FormFile(new MemoryStream(bytes), 0, bytes.Length, "file", "a.txt")
            {
                Headers = new HeaderDictionary(),
                ContentType = "text/plain"
            };

            var result = await controller.UploadDocument(
                CollectionId, new UploadRagDocumentRequest { File = file, Title = "t" }, Ct);

            Assert.IsType(expected, result);
        }
    }

    [Fact]
    public async Task ImportDocuments_WhenFilesWereQueued_AnswersAcceptedWithThePerFileIdsAndAFailedFileStaysInTheList()
    {
        var queued = new ImportDocumentResult("a.txt", true, Guid.NewGuid(), Status: RagDocumentStatus.Processing);
        var failed = new ImportDocumentResult("b.txt", false, Error: "bad");
        var controller = CreateController(Mock.Of<IRagManagementService>(), import: ImportReturning(queued, failed), extractor: Extractor());

        var result = await controller.ImportDocuments(CollectionId, ImportRequest(), Ct);

        var accepted = Assert.IsType<AcceptedResult>(result);
        var results = Assert.IsAssignableFrom<IReadOnlyList<ImportDocumentResult>>(accepted.Value);
        Assert.Equal(queued.DocumentId, results[0].DocumentId);
        Assert.False(results[1].Succeeded);
    }

    [Fact]
    public async Task ImportDocuments_WhenFilesWereIndexedOrAllFailed_StillAnswersOk()
    {
        var indexed = new ImportDocumentResult("a.txt", true, Guid.NewGuid(), 3, Status: RagDocumentStatus.Ready);
        var allFailed = new ImportDocumentResult("a.txt", false, Error: "bad");

        Assert.IsType<OkObjectResult>(await CreateController(
            Mock.Of<IRagManagementService>(), import: ImportReturning(indexed), extractor: Extractor()).ImportDocuments(CollectionId, ImportRequest(), Ct));
        Assert.IsType<OkObjectResult>(await CreateController(
            Mock.Of<IRagManagementService>(), import: ImportReturning(allFailed), extractor: Extractor()).ImportDocuments(CollectionId, ImportRequest(), Ct));
    }

    [Fact]
    public async Task ListDocuments_ReturnsTheProgressFieldsAndOnlyTheCallersTenantIsQueried()
    {
        var processing = Document(RagDocumentStatus.Processing) with { ChunksDone = 64, ChunksTotal = 130, Attempt = 1, Error = "boom" };
        var catalog = new Mock<IRagCatalogStore>();
        catalog
            .Setup(store => store.GetCollectionAsync(CollectionId, "tenant-a", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RagCollectionRecord
            {
                Id = CollectionId, TenantId = "tenant-a", Name = "c", Description = "", VectorStoreName = "v",
                EmbeddingDimensions = 2, IsEnabled = true, CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow
            });
        catalog
            .Setup(store => store.ListDocumentSummariesAsync(CollectionId, "tenant-a", It.IsAny<CancellationToken>()))
            .ReturnsAsync([processing]);
        var controller = CreateController(Mock.Of<IRagManagementService>(), catalog: catalog.Object);

        var result = await controller.ListDocuments(CollectionId, Ct);

        var ok = Assert.IsType<OkObjectResult>(result);
        var item = JsonSerializer.SerializeToElement(ok.Value).EnumerateArray().Single();
        Assert.Equal(64, item.GetProperty("ChunksDone").GetInt32());
        Assert.Equal(130, item.GetProperty("ChunksTotal").GetInt32());
        Assert.Equal(1, item.GetProperty("Attempt").GetInt32());
        Assert.Equal("boom", item.GetProperty("Error").GetString());
        catalog.Verify(store => store.ListDocumentSummariesAsync(CollectionId, "tenant-a", It.IsAny<CancellationToken>()), Times.Once);
        catalog.Verify(store => store.ListDocumentSummariesAsync(It.IsAny<Guid>(), It.Is<string>(tenant => tenant != "tenant-a"), It.IsAny<CancellationToken>()), Times.Never);
    }

    private static IDocumentContentExtractor Extractor()
    {
        var extractor = new Mock<IDocumentContentExtractor>();
        extractor
            .Setup(service => service.ExtractAsync(
                It.IsAny<string>(), It.IsAny<Stream>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Lari.AI.Core.Documents.Domain.DocumentContent("text"));
        return extractor.Object;
    }

    private static ImportRagCollectionRequest ImportRequest()
    {
        var bytes = new byte[] { 1, 2, 3 };
        return new ImportRagCollectionRequest
        {
            Files =
            [
                new FormFile(new MemoryStream(bytes), 0, bytes.Length, "files", "a.txt")
                {
                    Headers = new HeaderDictionary(),
                    ContentType = "text/plain"
                }
            ]
        };
    }

    private static IImportDocumentsService ImportReturning(params ImportDocumentResult[] results)
    {
        var import = new Mock<IImportDocumentsService>();
        import
            .Setup(service => service.ImportAsync(
                It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<RagImportItem>>(),
                It.IsAny<ChunkingOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(results);
        return import.Object;
    }

    private static IRagManagementService ManagementReturning(RagDocumentRecord document)
    {
        var management = new Mock<IRagManagementService>();
        management
            .Setup(service => service.AddDocumentAsync(
                It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<SaveRagDocumentCommand>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(document);
        management
            .Setup(service => service.AddDocumentAsync(
                It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<SaveRagDocumentCommand>(),
                It.IsAny<ChunkingOptions?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(document);
        return management.Object;
    }

    private static RagDocumentRecord Document(RagDocumentStatus status)
        => new(
            Guid.NewGuid(), "tenant-a", CollectionId, "Doc", string.Empty, [], 3, "doc.txt", "text/plain", "content",
            status, [], null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);

    private static RagAdminController CreateController(
        IRagManagementService management,
        IImportDocumentsService? import = null,
        IRagCatalogStore? catalog = null,
        IDocumentContentExtractor? extractor = null)
    {
        var settings = new Mock<IRagImportSettingsStore>();
        settings
            .Setup(store => store.GetAsync("tenant-a", It.IsAny<CancellationToken>()))
            .Returns(ValueTask.FromResult(RagImportSettings.CreateDefault("tenant-a")));
        var controller = new RagAdminController(
            catalog ?? RagCatalogStubs.WithAnyCollection(),
            management,
            extractor ?? Mock.Of<IDocumentContentExtractor>(),
            import ?? Mock.Of<IImportDocumentsService>(),
            settings.Object,
            Mock.Of<IRagDocumentPreviewService>(),
            Mock.Of<IRagPolicyStore>());
        var identity = new ClaimsIdentity([new Claim(LariClaimTypes.TenantId, "tenant-a")], "test");
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(identity) }
        };
        return controller;
    }

    private static RagDuplicateDocumentException DuplicateOf(RagDocumentRecord existing)
        => new(CollectionId, RagContentHash.Compute("content"), existing.Id, existing.Title, existing.Status);

    private static Mock<IRagManagementService> ManagementThrowingDuplicate(RagDocumentRecord existing)
    {
        var management = new Mock<IRagManagementService>();
        management
            .Setup(service => service.AddDocumentAsync(
                It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<SaveRagDocumentCommand>(),
                It.IsAny<ChunkingOptions?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(DuplicateOf(existing));
        return management;
    }

    private static FormFile TextFile()
    {
        var bytes = new byte[] { 1, 2, 3 };
        return new FormFile(new MemoryStream(bytes), 0, bytes.Length, "file", "a.txt")
        {
            Headers = new HeaderDictionary(),
            ContentType = "text/plain"
        };
    }

    [Fact]
    public async Task AddTextDocument_WhenTheCollectionAlreadyHoldsTheSameContent_Answers409NamingTheExistingDocument()
    {
        var existing = Document(RagDocumentStatus.Ready);
        var management = ManagementThrowingDuplicate(existing);
        var controller = CreateController(management.Object);

        var result = await controller.AddTextDocument(CollectionId, Request, Ct);

        var conflict = Assert.IsType<ConflictObjectResult>(result);
        var body = JsonSerializer.SerializeToElement(conflict.Value);
        Assert.Equal("rag_document_duplicate", body.GetProperty("code").GetString());
        Assert.Equal(existing.Id, body.GetProperty("existingDocumentId").GetGuid());
        Assert.Equal(existing.Title, body.GetProperty("existingTitle").GetString());
        Assert.Contains(existing.Id.ToString(), body.GetProperty("message").GetString(), StringComparison.Ordinal);
        management.Verify(service => service.UpdateDocumentAsync(
            It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<SaveRagDocumentCommand>(),
            It.IsAny<ChunkingOptions?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task AddTextDocument_WithReplace_UpdatesTheExistingDocumentInPlace()
    {
        var existing = Document(RagDocumentStatus.Ready);
        var management = ManagementThrowingDuplicate(existing);
        management
            .Setup(service => service.UpdateDocumentAsync(
                existing.Id, "tenant-a", It.IsAny<SaveRagDocumentCommand>(),
                It.IsAny<ChunkingOptions?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(existing with { Title = "Doc" });
        var controller = CreateController(management.Object);

        var result = await controller.AddTextDocument(CollectionId, Request, Ct, replace: true);

        var ok = Assert.IsType<OkObjectResult>(result);
        var body = JsonSerializer.SerializeToElement(ok.Value);
        Assert.True(body.GetProperty("Replaced").GetBoolean());
        Assert.Equal(existing.Id, body.GetProperty("Id").GetGuid());
        management.Verify(service => service.DeleteDocumentAsync(
            It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task AddTextDocument_WithReplace_CannotReplaceADocumentThatIsBeingDeleted()
    {
        var existing = Document(RagDocumentStatus.Deleting);
        var management = ManagementThrowingDuplicate(existing);
        var controller = CreateController(management.Object);

        var result = await controller.AddTextDocument(CollectionId, Request, Ct, replace: true);

        Assert.IsType<ConflictObjectResult>(result);
        management.Verify(service => service.UpdateDocumentAsync(
            It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<SaveRagDocumentCommand>(),
            It.IsAny<ChunkingOptions?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task UploadDocument_TheSameFileTwice_Answers409AndReplaceUpdatesTheExistingDocumentWithTheNewChunking()
    {
        var existing = Document(RagDocumentStatus.Ready);
        var management = ManagementThrowingDuplicate(existing);
        management
            .Setup(service => service.UpdateDocumentAsync(
                existing.Id, "tenant-a", It.IsAny<SaveRagDocumentCommand>(),
                It.IsAny<ChunkingOptions?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(existing);
        var controller = CreateController(management.Object, extractor: Extractor());

        var conflict = await controller.UploadDocument(
            CollectionId, new UploadRagDocumentRequest { File = TextFile(), Title = "t", MaxTokensPerChunk = 200 }, Ct);
        Assert.IsType<ConflictObjectResult>(conflict);

        var replaced = await controller.UploadDocument(
            CollectionId, new UploadRagDocumentRequest { File = TextFile(), Title = "t", MaxTokensPerChunk = 200 }, Ct, replace: true);

        Assert.IsType<OkObjectResult>(replaced);
        management.Verify(service => service.UpdateDocumentAsync(
            existing.Id, "tenant-a", It.IsAny<SaveRagDocumentCommand>(),
            It.Is<ChunkingOptions?>(options => options != null && options.MaxTokensPerChunk == 200), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task UpdateDocument_WhenTheNewContentIsAnotherDocumentsContent_Answers409()
    {
        var existing = Document(RagDocumentStatus.Ready);
        var other = Document(RagDocumentStatus.Ready);
        var catalog = new Mock<IRagCatalogStore>();
        catalog
            .Setup(store => store.GetDocumentAsync(existing.Id, "tenant-a", It.IsAny<CancellationToken>()))
            .ReturnsAsync(existing);
        var management = new Mock<IRagManagementService>();
        management
            .Setup(service => service.UpdateDocumentAsync(
                existing.Id, "tenant-a", It.IsAny<SaveRagDocumentCommand>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(DuplicateOf(other));
        var controller = CreateController(management.Object, catalog: catalog.Object);

        var result = await controller.UpdateDocument(existing.Id, Request, Ct);

        var conflict = Assert.IsType<ConflictObjectResult>(result);
        Assert.Equal(other.Id, JsonSerializer.SerializeToElement(conflict.Value).GetProperty("existingDocumentId").GetGuid());
    }
}
