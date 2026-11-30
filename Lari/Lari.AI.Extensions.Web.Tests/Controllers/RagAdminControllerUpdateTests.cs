using Lari.AI.Api.Controllers;
using Lari.AI.Core.Documents.Ports;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Runtime.Retrieval.Application;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using System.Security.Claims;
using System.Text.Json;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Controllers;

public sealed class RagAdminControllerUpdateTests
{
    private static readonly SaveRagCollectionRequest Request = new("Policies", null, null, true);

    [Fact]
    public async Task UpdateCollection_WhenTheEmbeddingChangeIsRefused_AnswersConflictWithAStableCode()
    {
        var management = new Mock<IRagManagementService>();
        management
            .Setup(service => service.UpdateCollectionAsync(
                It.IsAny<Guid>(), "tenant-a", It.IsAny<SaveRagCollectionCommand>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new RagEmbeddingChangeRefusedException("The embedding module or model cannot be changed."));
        var controller = CreateController(management.Object);

        var result = await controller.UpdateCollection(Guid.NewGuid(), Request, CancellationToken.None);

        var conflict = Assert.IsType<ConflictObjectResult>(result);
        var body = JsonSerializer.SerializeToElement(conflict.Value);
        Assert.Equal("rag_embedding_change_refused", body.GetProperty("code").GetString());
        Assert.Contains("cannot be changed", body.GetProperty("message").GetString());
    }

    [Fact]
    public async Task UpdateCollection_WhenTheDimensionChangeIsRefused_StillAnswersBadRequest()
    {
        var management = new Mock<IRagManagementService>();
        management
            .Setup(service => service.UpdateCollectionAsync(
                It.IsAny<Guid>(), "tenant-a", It.IsAny<SaveRagCollectionCommand>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("The embedding dimension cannot be changed after creation."));
        var controller = CreateController(management.Object);

        var result = await controller.UpdateCollection(Guid.NewGuid(), Request, CancellationToken.None);

        Assert.IsType<BadRequestObjectResult>(result);
    }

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
