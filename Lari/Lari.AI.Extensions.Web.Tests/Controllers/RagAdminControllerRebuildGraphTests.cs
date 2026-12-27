using System.Security.Claims;
using System.Text.Json;
using Lari.AI.Api.Controllers;
using Lari.AI.Core.Documents.Ports;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Runtime.Retrieval.Application;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Controllers;

/// <summary><c>POST /api/admin/rag/documents/{id}/rebuild-graph</c> status codes, codes and tenant scoping.</summary>
public sealed class RagAdminControllerRebuildGraphTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task RebuildGraph_ForAReadyDocument_AnswersAcceptedWithTheRebuildingDocument()
    {
        var id = Guid.NewGuid();
        var management = new Mock<IRagManagementService>();
        management
            .Setup(service => service.RebuildGraphAsync(id, "tenant-a", It.IsAny<CancellationToken>()))
            .ReturnsAsync(Document(id) with { Warning = "graph_incomplete", GraphRebuildUntil = DateTimeOffset.UtcNow.AddMinutes(2) });
        var controller = CreateController(management.Object);

        var result = await controller.RebuildGraph(id, Ct);

        var accepted = Assert.IsType<AcceptedResult>(result);
        var body = JsonSerializer.SerializeToElement(accepted.Value);
        Assert.Equal(id, body.GetProperty("Id").GetGuid());
        Assert.Equal((int)RagDocumentStatus.Ready, body.GetProperty("Status").GetInt32());
        Assert.True(body.GetProperty("GraphRebuildRunning").GetBoolean());
    }

    [Theory]
    [InlineData(RagGraphRebuildNotPossibleException.NotReady)]
    [InlineData(RagGraphRebuildNotPossibleException.NoGraphStore)]
    [InlineData(RagGraphRebuildNotPossibleException.AlreadyRunning)]
    public async Task RebuildGraph_WhenItCannotRunNow_AnswersConflictWithAStableCode(string code)
    {
        var management = new Mock<IRagManagementService>();
        management
            .Setup(service => service.RebuildGraphAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new RagGraphRebuildNotPossibleException(code, "reason"));
        var controller = CreateController(management.Object);

        var result = await controller.RebuildGraph(Guid.NewGuid(), Ct);

        var conflict = Assert.IsType<ConflictObjectResult>(result);
        Assert.Equal(code, JsonSerializer.SerializeToElement(conflict.Value).GetProperty("code").GetString());
    }

    [Fact]
    public async Task RebuildGraph_ForAnUnknownOrOtherTenantsDocument_AnswersNotFoundAndAsksOnlyForTheCallersTenant()
    {
        var id = Guid.NewGuid();
        var management = new Mock<IRagManagementService>();
        management
            .Setup(service => service.RebuildGraphAsync(id, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((RagDocumentRecord?)null);
        var controller = CreateController(management.Object);

        var result = await controller.RebuildGraph(id, Ct);

        Assert.IsType<NotFoundResult>(result);
        management.Verify(service => service.RebuildGraphAsync(id, "tenant-a", It.IsAny<CancellationToken>()), Times.Once);
        management.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task CheckVectors_ReportsTheDocumentsThatMissVectorsAndAsksOnlyForTheCallersTenant()
    {
        var collectionId = Guid.NewGuid();
        var missing = Guid.NewGuid();
        var management = new Mock<IRagManagementService>();
        management
            .Setup(service => service.CheckVectorsAsync(collectionId, "tenant-a", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RagVectorCheck(collectionId, 3, [missing]));
        var controller = CreateController(management.Object);

        var ok = Assert.IsType<OkObjectResult>(await controller.CheckVectors(collectionId, Ct));

        var body = JsonSerializer.SerializeToElement(ok.Value);
        Assert.Equal(3, body.GetProperty("documentsChecked").GetInt32());
        Assert.False(body.GetProperty("complete").GetBoolean());
        Assert.Equal(missing, body.GetProperty("documentsMissingVectors")[0].GetGuid());
    }

    [Fact]
    public async Task ReindexCollection_AnswersTheCountsAndNotFoundForAnUnknownCollection()
    {
        var collectionId = Guid.NewGuid();
        var management = new Mock<IRagManagementService>();
        management
            .Setup(service => service.ReindexCollectionAsync(collectionId, "tenant-a", false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RagReindexResult(collectionId, 4, 4, 3, [Guid.NewGuid()]));
        management
            .Setup(service => service.ReindexCollectionAsync(It.Is<Guid>(id => id != collectionId), "tenant-a", It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((RagReindexResult?)null);
        var controller = CreateController(management.Object);

        var ok = Assert.IsType<OkObjectResult>(await controller.ReindexCollection(collectionId, missingOnly: false, Ct));
        var body = JsonSerializer.SerializeToElement(ok.Value);
        Assert.Equal(4, body.GetProperty("requeued").GetInt32());
        Assert.Equal(3, body.GetProperty("ready").GetInt32());
        Assert.Equal(1, body.GetProperty("failed").GetArrayLength());
        Assert.IsType<NotFoundResult>(await controller.ReindexCollection(Guid.NewGuid(), cancellationToken: Ct));
    }

    [Fact]
    public async Task RebuildGraph_WhenTheManagementServiceCannotRebuild_AnswersBadRequest()
    {
        var management = new Mock<IRagManagementService>();
        management
            .Setup(service => service.RebuildGraphAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new NotSupportedException("not supported"));
        var controller = CreateController(management.Object);

        var result = await controller.RebuildGraph(Guid.NewGuid(), Ct);

        Assert.IsType<BadRequestObjectResult>(result);
    }

    [Fact]
    public void TheRebuildRoute_HasTheSamePermissionAsTheRetryRoute()
    {
        // Both sit on the controller, which requires lari.knowledge.manage.
        var authorize = Assert.Single(typeof(RagAdminController).GetCustomAttributes(typeof(AuthorizeAttribute), inherit: true).Cast<AuthorizeAttribute>());
        Assert.Equal(LariPermissions.KnowledgeManage, authorize.Policy);
        Assert.Null(authorize.Roles);
        Assert.Null(typeof(RagAdminController).GetMethod(nameof(RagAdminController.RebuildGraph))!
            .GetCustomAttributes(typeof(AllowAnonymousAttribute), inherit: true).SingleOrDefault());
        Assert.Equal(
            "documents/{documentId:guid}/rebuild-graph",
            ((HttpPostAttribute)typeof(RagAdminController).GetMethod(nameof(RagAdminController.RebuildGraph))!
                .GetCustomAttributes(typeof(HttpPostAttribute), inherit: true).Single()).Template);
    }

    private static RagDocumentRecord Document(Guid id)
        => new(
            id, "tenant-a", Guid.NewGuid(), "Doc", string.Empty, [], 3, "doc.txt", "text/plain", "content",
            RagDocumentStatus.Ready, ["c1"], null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);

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
