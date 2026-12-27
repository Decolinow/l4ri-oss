using System.Security.Claims;
using System.Text.Json;
using Lari.AI.Api.Controllers;
using Lari.AI.Core.Documents.Ports;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Runtime.Retrieval.Application;
using Lari.AI.Runtime.Retrieval.Infrastructure.InMemory;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.AI;
using Moq;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Controllers;

public sealed class RagAdminControllerDimensionAndTextChunkingTests
{
    private static readonly Guid CollectionId = Guid.NewGuid();
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task EmbeddingDimension_AnswersTheSizeTheModelReturns()
    {
        var controller = CreateController(new Mock<IRagManagementService>().Object, new SizedGenerator(768));

        var result = await controller.MeasureEmbeddingDimension(new RagEmbeddingDimensionRequest(), Ct);

        var ok = Assert.IsType<OkObjectResult>(result);
        Assert.Equal(768, JsonSerializer.SerializeToElement(ok.Value).GetProperty("dimensions").GetInt32());
    }

    [Fact]
    public async Task EmbeddingDimension_WhenTheModelFails_AnswersACodeWithoutTheProviderMessage()
    {
        var controller = CreateController(new Mock<IRagManagementService>().Object, new SizedGenerator(0));

        var result = await controller.MeasureEmbeddingDimension(new RagEmbeddingDimensionRequest(), Ct);

        var badRequest = Assert.IsType<BadRequestObjectResult>(result);
        var body = JsonSerializer.SerializeToElement(badRequest.Value);
        Assert.Equal("rag_embedding_probe_failed", body.GetProperty("code").GetString());
        Assert.DoesNotContain("secret", body.GetProperty("message").GetString());
    }

    [Fact]
    public async Task CreatingACollectionWithASizeTheModelDoesNotReturn_IsRefusedWithBothSizes()
    {
        var management = new Mock<IRagManagementService>(MockBehavior.Strict);
        var controller = CreateController(management.Object, new SizedGenerator(768));

        var result = await controller.CreateCollection(new SaveRagCollectionRequest("docs", null, 123, true, null, null, null, null, null), Ct);

        var body = JsonSerializer.SerializeToElement(Assert.IsType<BadRequestObjectResult>(result).Value);
        Assert.Equal("rag_dimension_mismatch", body.GetProperty("code").GetString());
        Assert.Contains("768", body.GetProperty("message").GetString());
        Assert.Contains("123", body.GetProperty("message").GetString());
    }

    [Fact]
    public async Task PastedText_WithChunkingFields_IndexesWithThem()
    {
        var added = new List<ChunkingOptions?>();
        var controller = CreateController(Management(added), new SizedGenerator(8));

        await controller.AddTextDocument(
            CollectionId,
            new SaveRagDocumentRequest("t", null, null, 3, null, null, "body",
                Strategy: ChunkingStrategyKind.MarkdownAware, MaxTokensPerChunk: 300, OverlapTokens: 0),
            Ct);

        var options = Assert.Single(added);
        Assert.Equal(new ChunkingOptions { MaxTokensPerChunk = 300, OverlapTokens = 0 }, options);
    }

    [Fact]
    public async Task PastedText_WithoutChunkingFields_KeepsTheServiceDefault()
    {
        var added = new List<ChunkingOptions?>();
        var controller = CreateController(Management(added), new SizedGenerator(8));

        await controller.AddTextDocument(
            CollectionId, new SaveRagDocumentRequest("t", null, null, 3, null, null, "body"), Ct);

        Assert.Null(Assert.Single(added));
    }

    private static IRagManagementService Management(List<ChunkingOptions?> added)
    {
        var management = new Mock<IRagManagementService>();
        management
            .Setup(service => service.AddDocumentAsync(
                CollectionId, "tenant-a", It.IsAny<SaveRagDocumentCommand>(), It.IsAny<ChunkingOptions?>(), It.IsAny<CancellationToken>()))
            .Callback<Guid, string, SaveRagDocumentCommand, ChunkingOptions?, CancellationToken>((_, _, _, options, _) => added.Add(options))
            .Returns((Guid collectionId, string tenantId, SaveRagDocumentCommand command, ChunkingOptions? _, CancellationToken _) =>
                ValueTask.FromResult(new RagDocumentRecord(
                    Guid.NewGuid(), tenantId, collectionId, command.Title, string.Empty, [], 3, command.FileName, command.ContentType,
                    command.Content, RagDocumentStatus.Ready, [], null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow)));
        return management.Object;
    }

    private static RagAdminController CreateController(IRagManagementService management, SizedGenerator generator)
        => new(
            RagCatalogStubs.WithAnyCollection(),
            management,
            new Mock<IDocumentContentExtractor>().Object,
            new Mock<IImportDocumentsService>().Object,
            new Mock<IRagImportSettingsStore>().Object,
            new Mock<IRagDocumentPreviewService>().Object,
            new InMemoryRagPolicyStore(),
            dimensionProbe: new EmbeddingDimensionProbe(generator))
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(LariClaimTypes.TenantId, "tenant-a")], "test"))
                }
            }
        };

    private sealed class SizedGenerator(int size) : IEmbeddingGenerator<string, Embedding<float>>
    {
        public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
            IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
            => size == 0
                ? throw new HttpRequestException("secret provider address")
                : Task.FromResult(new GeneratedEmbeddings<Embedding<float>>(values.Select(_ => new Embedding<float>(new float[size]))));

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}
