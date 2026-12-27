using System.Security.Claims;
using System.Text.Json;
using Lari.AI.Api.Controllers;
using Lari.AI.Core.Documents.Domain;
using Lari.AI.Core.Documents.Ports;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Runtime.Retrieval.Application;
using Lari.AI.Runtime.Retrieval.Infrastructure.InMemory;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Controllers;

/// <summary>
/// <c>policyId</c> on upload, preview and import selects a stored
/// <see cref="RagPolicy.Chunking"/> as the ingestion default. Precedence per
/// field: explicit request field, policy value, route default.
/// </summary>
public sealed class RagAdminControllerChunkingPolicyTests
{
    private static readonly Guid CollectionId = Guid.NewGuid();
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly ChunkingOptions PolicyChunking = new()
    {
        Strategy = ChunkingStrategyKind.SemanticSimilarity,
        MaxTokensPerChunk = 200,
        OverlapTokens = 20,
        SemanticBreakpointPercentile = 0.5
    };

    [Fact]
    public async Task Preview_WithPolicyAndNoChunkingFields_UsesThePolicyOptions()
    {
        var fixture = await Fixture.CreateAsync();
        var policy = await fixture.AddPolicyAsync("tenant-a", PolicyChunking);

        var result = await fixture.Controller.PreviewDocument(
            CollectionId, new PreviewRagDocumentRequest { File = File(), PolicyId = policy.Id }, Ct);

        Assert.IsType<OkObjectResult>(result);
        Assert.Equal(PolicyChunking, fixture.PreviewOptions.Single());
    }

    [Fact]
    public async Task Preview_WithoutPolicyOrFields_UsesTheRouteDefaults()
    {
        var fixture = await Fixture.CreateAsync();

        await fixture.Controller.PreviewDocument(CollectionId, new PreviewRagDocumentRequest { File = File() }, Ct);

        Assert.Equal(new ChunkingOptions(), fixture.PreviewOptions.Single());
    }

    [Fact]
    public async Task Preview_ExplicitFieldOverridesOnlyThatPolicyField()
    {
        var fixture = await Fixture.CreateAsync();
        var policy = await fixture.AddPolicyAsync("tenant-a", PolicyChunking);

        await fixture.Controller.PreviewDocument(
            CollectionId,
            new PreviewRagDocumentRequest { File = File(), PolicyId = policy.Id, MaxTokensPerChunk = 300 },
            Ct);

        Assert.Equal(PolicyChunking with { MaxTokensPerChunk = 300 }, fixture.PreviewOptions.Single());
    }

    [Fact]
    public async Task Preview_WithAPolicyWithoutChunking_BehavesLikeNoPolicy()
    {
        var fixture = await Fixture.CreateAsync();
        var policy = await fixture.AddPolicyAsync("tenant-a", chunking: null);

        await fixture.Controller.PreviewDocument(
            CollectionId, new PreviewRagDocumentRequest { File = File(), PolicyId = policy.Id }, Ct);

        Assert.Equal(new ChunkingOptions(), fixture.PreviewOptions.Single());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Preview_WithAnUnknownOrOtherTenantPolicy_AnswersNotFoundAndCreatesNothing(bool otherTenant)
    {
        var fixture = await Fixture.CreateAsync();
        var policyId = otherTenant
            ? (await fixture.AddPolicyAsync("tenant-b", PolicyChunking)).Id
            : Guid.NewGuid();

        var result = await fixture.Controller.PreviewDocument(
            CollectionId, new PreviewRagDocumentRequest { File = File(), PolicyId = policyId }, Ct);

        AssertPolicyNotFound(result);
        Assert.Empty(fixture.PreviewOptions);
    }

    [Fact]
    public async Task Preview_WithAStoredPolicyThatViolatesTheRule_AnswersBadRequestInsteadOfThrowing()
    {
        var fixture = await Fixture.CreateAsync();
        var policy = await fixture.AddPolicyAsync(
            "tenant-a", new ChunkingOptions { MaxTokensPerChunk = 100, OverlapTokens = 100 });

        var result = await fixture.Controller.PreviewDocument(
            CollectionId, new PreviewRagDocumentRequest { File = File(), PolicyId = policy.Id }, Ct);

        var badRequest = Assert.IsType<BadRequestObjectResult>(result);
        Assert.Contains(
            "The policy's chunking options are invalid",
            JsonSerializer.SerializeToElement(badRequest.Value).GetProperty("message").GetString());
        Assert.Empty(fixture.PreviewOptions);
    }

    [Fact]
    public async Task Preview_WithAnExplicitOverlapAtTheBudget_AnswersBadRequest()
    {
        var fixture = await Fixture.CreateAsync();

        var result = await fixture.Controller.PreviewDocument(
            CollectionId,
            new PreviewRagDocumentRequest { File = File(), MaxTokensPerChunk = 50, OverlapTokens = 50 },
            Ct);

        Assert.IsType<BadRequestObjectResult>(result);
        Assert.Empty(fixture.PreviewOptions);
    }

    [Fact]
    public async Task Upload_WithPolicyAndNoPreview_IndexesWithThePolicyOptions()
    {
        var fixture = await Fixture.CreateAsync();
        var policy = await fixture.AddPolicyAsync("tenant-a", PolicyChunking);

        var result = await fixture.Controller.UploadDocument(
            CollectionId, new UploadRagDocumentRequest { File = File(), Title = "t", PolicyId = policy.Id }, Ct);

        Assert.IsType<CreatedAtActionResult>(result);
        Assert.Equal(PolicyChunking, fixture.AddedOptions.Single());
    }

    [Fact]
    public async Task Upload_WithoutPolicyOrFieldsAndNoPreview_KeepsTheServiceDefault()
    {
        var fixture = await Fixture.CreateAsync();

        await fixture.Controller.UploadDocument(
            CollectionId, new UploadRagDocumentRequest { File = File(), Title = "t" }, Ct);

        Assert.Null(fixture.AddedOptions.Single());
    }

    [Fact]
    public async Task Upload_ExplicitFieldOverridesOnlyThatPolicyField()
    {
        var fixture = await Fixture.CreateAsync();
        var policy = await fixture.AddPolicyAsync("tenant-a", PolicyChunking);

        await fixture.Controller.UploadDocument(
            CollectionId,
            new UploadRagDocumentRequest { File = File(), Title = "t", PolicyId = policy.Id, OverlapTokens = 5 },
            Ct);

        Assert.Equal(PolicyChunking with { OverlapTokens = 5 }, fixture.AddedOptions.Single());
    }

    [Fact]
    public async Task Upload_WithAnotherTenantsPolicy_AnswersNotFoundAndCreatesNoDocument()
    {
        var fixture = await Fixture.CreateAsync();
        var policy = await fixture.AddPolicyAsync("tenant-b", PolicyChunking);

        var result = await fixture.Controller.UploadDocument(
            CollectionId, new UploadRagDocumentRequest { File = File(), Title = "t", PolicyId = policy.Id }, Ct);

        AssertPolicyNotFound(result);
        Assert.Empty(fixture.AddedOptions);
        Assert.Empty(fixture.ConsumedOptions);
    }

    [Fact]
    public async Task Upload_WithPreviewAndPolicy_ConsumesThePreviewWithTheResolvedOptions()
    {
        var fixture = await Fixture.CreateAsync();
        var policy = await fixture.AddPolicyAsync("tenant-a", PolicyChunking);

        var result = await fixture.Controller.UploadDocument(
            CollectionId,
            new UploadRagDocumentRequest { File = File(), Title = "t", PreviewId = Guid.NewGuid(), PolicyId = policy.Id },
            Ct);

        Assert.IsType<CreatedAtActionResult>(result);
        Assert.Equal(PolicyChunking, fixture.ConsumedOptions.Single());
        Assert.Equal(PolicyChunking, fixture.AddedOptions.Single());
    }

    [Fact]
    public async Task Upload_AfterAPreview_KeepsTheSamePageSpansAsADirectUpload()
    {
        var fixture = await Fixture.CreateAsync();

        await fixture.Controller.UploadDocument(
            CollectionId, new UploadRagDocumentRequest { File = File(), Title = "t" }, Ct);
        await fixture.Controller.UploadDocument(
            CollectionId,
            new UploadRagDocumentRequest { File = File(), Title = "t", PreviewId = Guid.NewGuid() },
            Ct);

        var direct = fixture.AddedCommands[0];
        var previewed = fixture.AddedCommands[1];
        Assert.NotNull(direct.PageSpans);
        Assert.Equal(direct.PageSpans, previewed.PageSpans);
    }

    [Fact]
    public async Task Upload_WithAPreviewMadeUnderADifferentPolicy_AnswersConflictPreviewMismatch()
    {
        var fixture = await Fixture.CreateAsync();
        fixture.ConsumeThrows = new RagPreviewMismatchException(Guid.NewGuid());
        var policy = await fixture.AddPolicyAsync("tenant-a", PolicyChunking);

        var result = await fixture.Controller.UploadDocument(
            CollectionId,
            new UploadRagDocumentRequest { File = File(), Title = "t", PreviewId = Guid.NewGuid(), PolicyId = policy.Id },
            Ct);

        var conflict = Assert.IsType<ConflictObjectResult>(result);
        Assert.Equal(
            "PreviewMismatch",
            JsonSerializer.SerializeToElement(conflict.Value).GetProperty("message").GetString());
        Assert.Empty(fixture.AddedOptions);
    }

    [Fact]
    public async Task Import_WithPolicy_UsesThePolicyOptionsAndTheCallerTenantOnly()
    {
        var fixture = await Fixture.CreateAsync();
        var policy = await fixture.AddPolicyAsync("tenant-a", PolicyChunking);

        var result = await fixture.Controller.ImportDocuments(
            CollectionId,
            new ImportRagCollectionRequest { Files = [File("a.txt")], PolicyId = policy.Id, MaxTokensPerChunk = 250 },
            Ct);

        Assert.IsType<OkObjectResult>(result);
        Assert.Equal(PolicyChunking with { MaxTokensPerChunk = 250 }, fixture.ImportOptions.Single());
    }

    [Fact]
    public async Task Import_WithAnotherTenantsPolicy_AnswersNotFoundAndImportsNothing()
    {
        var fixture = await Fixture.CreateAsync();
        var policy = await fixture.AddPolicyAsync("tenant-b", PolicyChunking);

        var result = await fixture.Controller.ImportDocuments(
            CollectionId,
            new ImportRagCollectionRequest { Files = [File("a.txt")], PolicyId = policy.Id },
            Ct);

        AssertPolicyNotFound(result);
        Assert.Empty(fixture.ImportOptions);
    }

    private static void AssertPolicyNotFound(IActionResult result)
    {
        var notFound = Assert.IsType<NotFoundObjectResult>(result);
        Assert.Equal(
            "rag_policy_not_found",
            JsonSerializer.SerializeToElement(notFound.Value).GetProperty("code").GetString());
    }

    private static IFormFile File(string fileName = "a.txt")
    {
        var bytes = new byte[] { 1, 2, 3, 4 };
        return new FormFile(new MemoryStream(bytes), 0, bytes.Length, "file", fileName)
        {
            Headers = new HeaderDictionary(),
            ContentType = "text/plain"
        };
    }

    private sealed class Fixture
    {
        private readonly InMemoryRagPolicyStore _policies = new();

        public RagAdminController Controller { get; private set; } = null!;
        public List<ChunkingOptions> PreviewOptions { get; } = [];
        public List<ChunkingOptions?> AddedOptions { get; } = [];
        public List<ChunkingOptions> ConsumedOptions { get; } = [];
        public List<ChunkingOptions> ImportOptions { get; } = [];
        public Exception? ConsumeThrows { get; set; }
        public List<SaveRagDocumentCommand> AddedCommands { get; } = [];
        public IReadOnlyList<SourceSpan> PageSpans { get; } = [new SourceSpan(1, 0, 5), new SourceSpan(2, 5, 9)];

        public static Task<Fixture> CreateAsync()
        {
            var fixture = new Fixture();
            fixture.Build();
            return Task.FromResult(fixture);
        }

        public async Task<RagPolicy> AddPolicyAsync(string tenantId, ChunkingOptions? chunking)
        {
            var policy = RagPolicy.CreateDefault(tenantId, $"P-{Guid.NewGuid():N}") with { Chunking = chunking };
            await _policies.UpsertAsync(policy, TestContext.Current.CancellationToken);
            return policy;
        }

        private void Build()
        {
            var settings = new Mock<IRagImportSettingsStore>();
            settings
                .Setup(store => store.GetAsync("tenant-a", It.IsAny<CancellationToken>()))
                .Returns(ValueTask.FromResult(RagImportSettings.CreateDefault("tenant-a")));

            var extractor = new Mock<IDocumentContentExtractor>();
            extractor
                .Setup(service => service.ExtractAsync(
                    It.IsAny<string>(), It.IsAny<Stream>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new DocumentContent("some content") { PageSpans = PageSpans });

            var preview = new Mock<IRagDocumentPreviewService>();
            preview
                .Setup(service => service.CreatePreviewAsync(
                    It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long>(),
                    It.IsAny<Stream>(), It.IsAny<ChunkingOptions>(), It.IsAny<CancellationToken>()))
                .Callback<string, Guid, string, string, long, Stream, ChunkingOptions, CancellationToken>(
                    (_, _, _, _, _, _, options, _) => PreviewOptions.Add(options))
                .Returns(ValueTask.FromResult<RagDocumentPreview>(null!));
            preview
                .Setup(service => service.ConsumePreviewAsync(
                    It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<byte[]>(),
                    It.IsAny<ChunkingOptions>(), It.IsAny<CancellationToken>()))
                .Returns<string, Guid, Guid, byte[], ChunkingOptions, CancellationToken>((_, _, _, _, options, _) =>
                {
                    if (ConsumeThrows is not null)
                    {
                        throw ConsumeThrows;
                    }

                    ConsumedOptions.Add(options);
                    return ValueTask.FromResult(new RagPreviewContent("previewed content", PageSpans));
                });

            var management = new Mock<IRagManagementService>();
            management
                .Setup(service => service.AddDocumentAsync(
                    It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<SaveRagDocumentCommand>(),
                    It.IsAny<ChunkingOptions?>(), It.IsAny<CancellationToken>()))
                .Callback<Guid, string, SaveRagDocumentCommand, ChunkingOptions?, CancellationToken>(
                    (_, _, command, options, _) =>
                    {
                        AddedOptions.Add(options);
                        AddedCommands.Add(command);
                    })
                .Returns(ValueTask.FromResult(new RagDocumentRecord(
                    Guid.NewGuid(), "tenant-a", CollectionId, "t", string.Empty, [], 3, "a.txt", "text/plain", "c",
                    RagDocumentStatus.Ready, [], null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow)));

            var import = new Mock<IImportDocumentsService>();
            import
                .Setup(service => service.ImportAsync(
                    It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<RagImportItem>>(),
                    It.IsAny<ChunkingOptions>(), It.IsAny<CancellationToken>()))
                .Callback<Guid, string, IReadOnlyList<RagImportItem>, ChunkingOptions, CancellationToken>(
                    (_, _, _, options, _) => ImportOptions.Add(options))
                .ReturnsAsync([]);

            Controller = new RagAdminController(
                RagCatalogStubs.WithAnyCollection(),
                management.Object,
                extractor.Object,
                import.Object,
                settings.Object,
                preview.Object,
                _policies);
            var identity = new ClaimsIdentity([new Claim(LariClaimTypes.TenantId, "tenant-a")], "test");
            Controller.ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(identity) }
            };
        }
    }
}
