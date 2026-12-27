using System.Security.Claims;
using System.Text.Json;
using Lari.AI.Api.Controllers;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Documents.Ports;
using Lari.AI.Core.Identity.Auditing;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Identity.Infrastructure.InMemory;
using Lari.AI.Runtime.Retrieval.Application;
using Lari.AI.Runtime.Retrieval.Infrastructure.InMemory;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Controllers;

public sealed class KnowledgeSourceDownloadTests
{
    private const string Tenant = "tenant-a";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Harness
    {
        public InMemoryRagCatalogStore Catalog { get; } = new();
        public InMemoryRagSourceSettingsStore Settings { get; } = new();
        public InMemorySecurityAuditStore Audit { get; } = new();
        public Mock<IRagSourceFileStore> Files { get; } = new();
        public RagCollectionRecord Collection { get; private set; } = null!;
        public RagDocumentRecord Document { get; private set; } = null!;
        public AgentDefinition Agent { get; set; } = null!;

        public static async Task<Harness> CreateAsync(bool allow = true, string fileName = "Refund policy.pdf")
        {
            var harness = new Harness();
            var now = DateTimeOffset.UtcNow;
            harness.Collection = new RagCollectionRecord
            {
                Id = Guid.NewGuid(),
                TenantId = Tenant,
                Name = "Policies",
                VectorStoreName = "vectors",
                EmbeddingDimensions = 2,
                IsEnabled = true,
                CreatedAt = now,
                UpdatedAt = now
            };
            await harness.Catalog.UpsertCollectionAsync(harness.Collection, Ct);
            harness.Document = new RagDocumentRecord(
                Guid.NewGuid(), Tenant, harness.Collection.Id, "Refunds", "", [], 3, fileName, "text/html",
                "content", RagDocumentStatus.Ready, [], null, now, now)
            {
                SourceFile = new RagSourceFile("rev1", fileName, "text/html", 5)
            };
            await harness.Catalog.UpsertDocumentAsync(harness.Document, Ct);
            harness.Agent = AgentDefinitions.CreateDefault("assistant", "Helpful assistant")
                with { KnowledgeBases = [harness.Collection.Id.ToString()] };
            harness.Files
                .Setup(store => store.OpenReadAsync(
                    new RagSourceFileKey(Tenant, harness.Collection.Id, harness.Document.Id, "rev1"), It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => new MemoryStream("bytes"u8.ToArray()));
            await harness.Settings.SetAllowDownloadAsync(Tenant, allow, Ct);
            return harness;
        }

        public KnowledgeSourcesController Controller(params Claim[] claims)
        {
            var identity = new ClaimsIdentity(
                [new Claim(LariClaimTypes.TenantId, Tenant), new Claim(ClaimTypes.NameIdentifier, "user-1"), .. claims], "test");
            return new KnowledgeSourcesController(
                Catalog, new InMemoryAgentRegistry([Agent]), Settings, Files.Object, audit: Audit)
            {
                ControllerContext = new ControllerContext
                {
                    HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(identity) }
                }
            };
        }

        public Task<IActionResult> DownloadAsync(KnowledgeSourcesController controller, string? id = null)
            => controller.Download(id ?? Document.Id.ToString(), Ct);
    }

    private static Claim Runs => new(LariClaimTypes.Permission, LariPermissions.RunsExecute);
    private static Claim Manage => new(LariClaimTypes.Permission, LariPermissions.KnowledgeManage);

    private static void AssertNotAvailable(IActionResult result)
    {
        var notFound = Assert.IsType<NotFoundObjectResult>(result);
        var body = JsonSerializer.SerializeToElement(notFound.Value);
        Assert.Equal("rag_source_not_available", body.GetProperty("code").GetString());
        Assert.Equal("The source file is not available.", body.GetProperty("message").GetString());
    }

    [Fact]
    public async Task SomeoneWhoCanRunAnAgentWithTheCollectionGetsAnInertAttachment_AndItIsAudited()
    {
        var harness = await Harness.CreateAsync();
        var controller = harness.Controller(Runs);

        var file = Assert.IsType<FileStreamResult>(await harness.DownloadAsync(controller));

        Assert.Equal("application/octet-stream", file.ContentType);
        Assert.Equal("Refund policy.pdf", file.FileDownloadName);
        Assert.Equal("nosniff", controller.Response.Headers["X-Content-Type-Options"].ToString());
        Assert.Equal("private, no-store", controller.Response.Headers.CacheControl.ToString());
        var entry = Assert.Single(await harness.Audit.ListAsync(Tenant, "user-1", 10, Ct));
        Assert.Equal(SecurityAuditAction.KnowledgeSourceDownloaded, entry.Action);
        Assert.Equal(harness.Document.Id.ToString(), entry.Identifier);
    }

    [Fact]
    public async Task EveryRefusalIsTheSameAnswer_AndNothingIsAudited()
    {
        var harness = await Harness.CreateAsync();

        AssertNotAvailable(await harness.DownloadAsync(harness.Controller(Runs), Guid.NewGuid().ToString()));
        AssertNotAvailable(await harness.DownloadAsync(harness.Controller(Runs), "not-a-guid"));
        // No permission to run agents and none to manage knowledge.
        AssertNotAvailable(await harness.DownloadAsync(harness.Controller()));
        // An agent the caller cannot run does not open the collection.
        harness.Agent = harness.Agent with { RequiredRoles = ["Auditors"] };
        AssertNotAvailable(await harness.DownloadAsync(harness.Controller(Runs)));
        // Nor does a disabled one, or one without the collection.
        harness.Agent = harness.Agent with { RequiredRoles = [], IsEnabled = false };
        AssertNotAvailable(await harness.DownloadAsync(harness.Controller(Runs)));
        harness.Agent = harness.Agent with { IsEnabled = true, KnowledgeBases = ["another"] };
        AssertNotAvailable(await harness.DownloadAsync(harness.Controller(Runs)));

        Assert.Empty(await harness.Audit.ListAsync(Tenant, null, 10, Ct));
    }

    [Fact]
    public async Task TheTenantSwitchAndTheDocumentChoiceApplyAtOnce_EvenToAKnowledgeAdministrator()
    {
        var harness = await Harness.CreateAsync(allow: false);
        var admin = harness.Controller(Manage);

        AssertNotAvailable(await harness.DownloadAsync(admin));

        await harness.Settings.SetAllowDownloadAsync(Tenant, true, Ct);
        Assert.IsType<FileStreamResult>(await harness.DownloadAsync(admin));

        await harness.Settings.SetReferenceOnlyAsync(Tenant, harness.Document.Id, true, Ct);
        AssertNotAvailable(await harness.DownloadAsync(admin));

        await harness.Settings.SetReferenceOnlyAsync(Tenant, harness.Document.Id, false, Ct);
        await harness.Settings.SetAllowDownloadAsync(Tenant, false, Ct);
        AssertNotAvailable(await harness.DownloadAsync(admin));
    }

    [Fact]
    public async Task ADocumentWithoutAStoredFileOrBeingDeletedIsNotAvailable()
    {
        var harness = await Harness.CreateAsync();

        await harness.Catalog.UpsertDocumentAsync(harness.Document with { SourceFile = null }, Ct);
        AssertNotAvailable(await harness.DownloadAsync(harness.Controller(Manage)));

        await harness.Catalog.UpsertDocumentAsync(harness.Document with { Status = RagDocumentStatus.Deleting }, Ct);
        AssertNotAvailable(await harness.DownloadAsync(harness.Controller(Manage)));
    }

    [Fact]
    public async Task TheLookupListsOnlyWhatTheCallerCanDownload()
    {
        var harness = await Harness.CreateAsync();
        var request = new LookupRagSourcesRequest([harness.Document.Id, Guid.NewGuid()]);

        async Task<int> CountAsync(params Claim[] claims)
        {
            var ok = Assert.IsType<OkObjectResult>(await harness.Controller(claims).Lookup(request, Ct));
            return JsonSerializer.SerializeToElement(ok.Value).GetProperty("sources").GetArrayLength();
        }

        Assert.Equal(1, await CountAsync(Runs));
        Assert.Equal(0, await CountAsync());
        await harness.Settings.SetReferenceOnlyAsync(Tenant, harness.Document.Id, true, Ct);
        Assert.Equal(0, await CountAsync(Manage));
        Assert.IsType<BadRequestObjectResult>(await harness.Controller(Runs).Lookup(
            new LookupRagSourcesRequest(Enumerable.Range(0, 101).Select(_ => Guid.NewGuid()).ToArray()), Ct));
    }

    [Theory]
    [InlineData("..\\..\\etc/passwd", "passwd")]
    [InlineData("a\r\nb\".txt", "ab_.txt")]
    [InlineData("invoice‮fdp.exe", "invoicefdp.exe")]
    [InlineData("CON.txt", "_CON.txt")]
    [InlineData("  ...  ", "document")]
    [InlineData("", "document")]
    public async Task TheDownloadNameIsSanitized(string stored, string offered)
    {
        var harness = await Harness.CreateAsync(fileName: stored);

        var file = Assert.IsType<FileStreamResult>(await harness.DownloadAsync(harness.Controller(Manage)));

        Assert.Equal(offered, file.FileDownloadName);
    }

    [Fact]
    public async Task AnAdministratorReadsAndChangesTheSwitchAndTheDocumentChoice()
    {
        var harness = await Harness.CreateAsync(allow: false);
        var controller = new RagAdminController(
            harness.Catalog,
            Mock.Of<IRagManagementService>(),
            Mock.Of<IDocumentContentExtractor>(),
            Mock.Of<IImportDocumentsService>(),
            Mock.Of<IRagImportSettingsStore>(),
            Mock.Of<IRagDocumentPreviewService>(),
            Mock.Of<IRagPolicyStore>(),
            sourceSettings: harness.Settings)
        {
            ControllerContext = harness.Controller(Manage).ControllerContext
        };

        static JsonElement Body(IActionResult result) => JsonSerializer.SerializeToElement(Assert.IsType<OkObjectResult>(result).Value);

        Assert.False(Body(await controller.GetSourceSettings(Ct)).GetProperty("allowSourceDownload").GetBoolean());
        await controller.UpdateSourceSettings(new SaveRagSourceSettingsRequest(true), Ct);
        Assert.True(await harness.Settings.GetAllowDownloadAsync(Tenant, Ct));
        Assert.IsType<BadRequestObjectResult>(await controller.UpdateSourceSettings(new SaveRagSourceSettingsRequest(), Ct));

        var changed = Body(await controller.UpdateSourceAccess(
            harness.Document.Id, new SaveRagSourceAccessRequest(RagSourceAccess.ReferenceOnly), Ct));
        Assert.Equal((int)RagSourceAccess.ReferenceOnly, changed.GetProperty("SourceAccess").GetInt32());
        Assert.True(changed.GetProperty("HasSourceFile").GetBoolean());
        Assert.False(changed.TryGetProperty("SourceFile", out _));
        Assert.IsType<NotFoundResult>(await controller.UpdateSourceAccess(
            Guid.NewGuid(), new SaveRagSourceAccessRequest(RagSourceAccess.ReferenceOnly), Ct));
    }
}
