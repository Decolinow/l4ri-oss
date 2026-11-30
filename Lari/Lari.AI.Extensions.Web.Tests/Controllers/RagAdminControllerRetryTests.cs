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

/// <summary><c>POST /api/admin/rag/documents/{id}/retry</c> status codes and tenant scoping.</summary>
public sealed class RagAdminControllerRetryTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task RetryDocument_ForAFailedDocument_AnswersAcceptedWithTheProcessingDocument()
    {
        var id = Guid.NewGuid();
        var management = new Mock<IRagManagementService>();
        management
            .Setup(service => service.RetryDocumentAsync(id, "tenant-a", It.IsAny<CancellationToken>()))
            .ReturnsAsync(Document(id, RagDocumentStatus.Processing));
        var controller = CreateController(management.Object);

        var result = await controller.RetryDocument(id, Ct);

        var accepted = Assert.IsType<AcceptedResult>(result);
        var body = JsonSerializer.SerializeToElement(accepted.Value);
        Assert.Equal(id, body.GetProperty("Id").GetGuid());
        Assert.Equal((int)RagDocumentStatus.Processing, body.GetProperty("Status").GetInt32());
    }

    [Fact]
    public async Task RetryDocument_ForADocumentThatIsNotFailed_AnswersConflictWithAStableCode()
    {
        var id = Guid.NewGuid();
        var management = new Mock<IRagManagementService>();
        management
            .Setup(service => service.RetryDocumentAsync(id, "tenant-a", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new RagDocumentNotRetryableException(id, RagDocumentStatus.Ready));
        var controller = CreateController(management.Object);

        var result = await controller.RetryDocument(id, Ct);

        var conflict = Assert.IsType<ConflictObjectResult>(result);
        Assert.Equal(
            "rag_document_not_failed",
            JsonSerializer.SerializeToElement(conflict.Value).GetProperty("code").GetString());
    }

    [Fact]
    public async Task RetryDocument_ForAnUnknownOrOtherTenantsDocument_AnswersNotFoundAndAsksOnlyForTheCallersTenant()
    {
        var id = Guid.NewGuid();
        var management = new Mock<IRagManagementService>();
        management
            .Setup(service => service.RetryDocumentAsync(id, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((RagDocumentRecord?)null);
        var controller = CreateController(management.Object);

        var result = await controller.RetryDocument(id, Ct);

        Assert.IsType<NotFoundResult>(result);
        management.Verify(service => service.RetryDocumentAsync(id, "tenant-a", It.IsAny<CancellationToken>()), Times.Once);
        management.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task RetryDocument_WhenTheManagementServiceCannotRetry_AnswersBadRequest()
    {
        var management = new Mock<IRagManagementService>();
        management
            .Setup(service => service.RetryDocumentAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new NotSupportedException("not supported"));
        var controller = CreateController(management.Object);

        var result = await controller.RetryDocument(Guid.NewGuid(), Ct);

        Assert.IsType<BadRequestObjectResult>(result);
    }

    private static RagDocumentRecord Document(Guid id, RagDocumentStatus status)
        => new(
            id, "tenant-a", Guid.NewGuid(), "Doc", string.Empty, [], 3, "doc.txt", "text/plain", "content",
            status, [], null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);

    private static RagAdminController CreateController(IRagManagementService management)
    {
        var controller = new RagAdminController(
            Mock.Of<IRagCatalogStore>(),
            management,
            Mock.Of<IDocumentContentExtractor>(),
            Mock.Of<IImportDocumentsService>(),
            Mock.Of<IRagImportSettingsStore>(),
            Mock.Of<IRagDocumentPreviewService>(),
            Mock.Of<IRagPolicyStore>());
        var identity = new ClaimsIdentity([new Claim(LariClaimTypes.TenantId, "tenant-a")], "test");
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(identity) }
        };
        return controller;
    }
}
