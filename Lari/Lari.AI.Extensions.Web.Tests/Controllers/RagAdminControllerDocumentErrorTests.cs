using System.Security.Claims;
using System.Text.Json;
using Lari.AI.Api.Controllers;
using Lari.AI.Core.Documents.Domain;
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

public sealed class RagAdminControllerDocumentErrorTests
{
    private static readonly Guid CollectionId = Guid.NewGuid();

    [Fact]
    public async Task UploadDocument_WhenTheExtractorRejectsTheFile_AnswersBadRequestWithTheStableCode()
    {
        var extractor = ThrowingExtractor(new InvalidDataException("The archive is suspicious."));
        var controller = CreateController(extractor.Object);

        var result = await controller.UploadDocument(
            CollectionId, new UploadRagDocumentRequest { File = File("broken.docx"), Title = "t" }, CancellationToken.None);

        AssertMalformed(result, "The archive is suspicious.");
    }

    [Fact]
    public async Task UploadDocument_WhenTheServerFails_KeepsItsCurrentStatusMapping()
    {
        var extractor = ThrowingExtractor(new InvalidOperationException("vector store unavailable"));
        var controller = CreateController(extractor.Object);

        var result = await controller.UploadDocument(
            CollectionId, new UploadRagDocumentRequest { File = File("a.docx"), Title = "t" }, CancellationToken.None);

        Assert.IsType<BadRequestObjectResult>(result);
        Assert.DoesNotContain("document_malformed", JsonSerializer.Serialize(((BadRequestObjectResult)result).Value));
    }

    [Fact]
    public async Task PreviewDocument_WhenTheFileIsMalformed_AnswersBadRequestNotServiceUnavailable()
    {
        var preview = new Mock<IRagDocumentPreviewService>();
        preview
            .Setup(service => service.CreatePreviewAsync(
                "tenant-a", CollectionId, "broken.xlsx", It.IsAny<string>(), It.IsAny<long>(),
                It.IsAny<Stream>(), It.IsAny<ChunkingOptions>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidDataException("The workbook is corrupt."));
        var controller = CreateController(Mock.Of<IDocumentContentExtractor>(), preview: preview.Object);

        var result = await controller.PreviewDocument(
            CollectionId, new PreviewRagDocumentRequest { File = File("broken.xlsx") }, CancellationToken.None);

        AssertMalformed(result, "The workbook is corrupt.");
    }

    [Fact]
    public async Task PreviewDocument_WhenTheServerFails_StillAnswersServiceUnavailable()
    {
        var preview = new Mock<IRagDocumentPreviewService>();
        preview
            .Setup(service => service.CreatePreviewAsync(
                It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long>(),
                It.IsAny<Stream>(), It.IsAny<ChunkingOptions>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("no embedding module"));
        var controller = CreateController(Mock.Of<IDocumentContentExtractor>(), preview: preview.Object);

        var result = await controller.PreviewDocument(
            CollectionId, new PreviewRagDocumentRequest { File = File("a.docx") }, CancellationToken.None);

        Assert.Equal(StatusCodes.Status503ServiceUnavailable, Assert.IsType<ObjectResult>(result).StatusCode);
    }

    [Fact]
    public async Task ImportDocuments_WhenOneFileIsMalformed_AbortsTheBatchNamingTheFile()
    {
        var extractor = new Mock<IDocumentContentExtractor>();
        extractor
            .Setup(service => service.ExtractAsync(
                It.IsAny<string>(), It.IsAny<Stream>(), "good.docx", It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DocumentContent("good text"));
        extractor
            .Setup(service => service.ExtractAsync(
                It.IsAny<string>(), It.IsAny<Stream>(), "bad.docx", It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidDataException("The archive is corrupt."));
        var import = new Mock<IImportDocumentsService>(MockBehavior.Strict);
        var controller = CreateController(extractor.Object, import: import.Object);

        var result = await controller.ImportDocuments(
            CollectionId,
            new ImportRagCollectionRequest { Files = [File("good.docx"), File("bad.docx")] },
            CancellationToken.None);

        var body = AssertMalformed(result, "The archive is corrupt.");
        Assert.Contains("'bad.docx'", body.GetProperty("message").GetString());
        import.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ImportDocuments_WhenTheCollectionIsUnknown_AnswersNotFoundBeforeReadingAnyFile()
    {
        var extractor = new Mock<IDocumentContentExtractor>(MockBehavior.Strict);
        var import = new Mock<IImportDocumentsService>(MockBehavior.Strict);
        var controller = CreateController(extractor.Object, import: import.Object, catalog: Mock.Of<IRagCatalogStore>());

        var result = await controller.ImportDocuments(
            CollectionId,
            new ImportRagCollectionRequest { Files = [File("a.txt")] },
            CancellationToken.None);

        Assert.IsType<NotFoundObjectResult>(result);
        extractor.VerifyNoOtherCalls();
        import.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task AddTextDocument_WhenTheReplacementIsTooLarge_AnswersPayloadTooLarge()
    {
        var management = new Mock<IRagManagementService>();
        management
            .Setup(service => service.AddDocumentAsync(CollectionId, "tenant-a", It.IsAny<SaveRagDocumentCommand>(), It.IsAny<ChunkingOptions?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new RagDuplicateDocumentException(CollectionId, "hash", Guid.NewGuid(), "old", RagDocumentStatus.Ready));
        management
            .Setup(service => service.UpdateDocumentAsync(It.IsAny<Guid>(), "tenant-a", It.IsAny<SaveRagDocumentCommand>(), It.IsAny<ChunkingOptions?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new RagDocumentTooLargeException("chunks", 2, 1));
        var controller = CreateController(Mock.Of<IDocumentContentExtractor>(), management: management.Object);

        var result = await controller.AddTextDocument(
            CollectionId, new SaveRagDocumentRequest("t", null, null, 3, null, null, "text"), CancellationToken.None, replace: true);

        Assert.Equal(StatusCodes.Status413PayloadTooLarge, Assert.IsAssignableFrom<ObjectResult>(result).StatusCode);
    }

    private static JsonElement AssertMalformed(IActionResult result, string expectedMessagePart)
    {
        var badRequest = Assert.IsType<BadRequestObjectResult>(result);
        var body = JsonSerializer.SerializeToElement(badRequest.Value);
        Assert.Equal("document_malformed", body.GetProperty("code").GetString());
        Assert.Contains(expectedMessagePart, body.GetProperty("message").GetString());
        return body;
    }

    private static Mock<IDocumentContentExtractor> ThrowingExtractor(Exception exception)
    {
        var extractor = new Mock<IDocumentContentExtractor>();
        extractor
            .Setup(service => service.ExtractAsync(
                It.IsAny<string>(), It.IsAny<Stream>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(exception);
        return extractor;
    }

    private static IFormFile File(string fileName)
    {
        var bytes = new byte[] { 1, 2, 3, 4 };
        return new FormFile(new MemoryStream(bytes), 0, bytes.Length, "file", fileName)
        {
            Headers = new HeaderDictionary(),
            ContentType = "application/octet-stream"
        };
    }

    private static RagAdminController CreateController(
        IDocumentContentExtractor extractor,
        IImportDocumentsService? import = null,
        IRagDocumentPreviewService? preview = null,
        IRagCatalogStore? catalog = null,
        IRagManagementService? management = null)
    {
        var settings = new Mock<IRagImportSettingsStore>();
        settings
            .Setup(store => store.GetAsync("tenant-a", It.IsAny<CancellationToken>()))
            .Returns(ValueTask.FromResult(RagImportSettings.CreateDefault("tenant-a")));
        var controller = new RagAdminController(
            catalog ?? RagCatalogStubs.WithAnyCollection(),
            management ?? Mock.Of<IRagManagementService>(),
            extractor,
            import ?? Mock.Of<IImportDocumentsService>(),
            settings.Object,
            preview ?? Mock.Of<IRagDocumentPreviewService>(),
            Mock.Of<IRagPolicyStore>());
        var identity = new ClaimsIdentity([new Claim(LariClaimTypes.TenantId, "tenant-a")], "test");
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(identity) }
        };
        return controller;
    }
}
