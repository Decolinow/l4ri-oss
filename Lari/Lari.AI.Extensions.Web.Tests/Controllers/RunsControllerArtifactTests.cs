using System.Security.Claims;
using System.Text;
using Lari.AI.Api.Controllers;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Runtime.Agents.Files;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Conversations.Infrastructure.InMemory;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Lari.AI.Runtime.Runs.Orchestration;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Controllers;

/// <summary>The artifact routes apply the run's access rule, read only what was recorded for that run, and always serve plain-text downloads.</summary>
public sealed class RunsControllerArtifactTests
{
    private const string Tenant = "t1";
    private const string Content = "# Report\n{\"a\":1}";

    private sealed class Fixture
    {
        public InMemoryRunStore Runs { get; } = new();
        public InMemoryRunArtifactStore Artifacts { get; } = new();
        public Mock<IAgentFileStore> Files { get; } = new();
        public AgentRunId RunId { get; } = AgentRunId.Create();

        public async Task<Fixture> SeedAsync(string name = "report.md")
        {
            await Runs.CreateAsync(new AgentRun(RunId, AgentId.Create(), AgentVersionId.Create(), AgentRunState.Completed, "hi", Tenant, DateTimeOffset.UtcNow)
            { UserId = "u1" });
            await Artifacts.AddRangeAsync([new RunArtifactRecord(Tenant, RunId, "f1", name, "artifacts/" + name, 17, "AB", "u1", "s1", DateTimeOffset.UtcNow)]);
            // The store answers only for the owner the record names: any other identity reads nothing.
            Files.Setup(store => store.OpenReadAsync("f1", Tenant, "u1", It.IsAny<CancellationToken>(), "s1"))
                .ReturnsAsync(() => new MemoryStream(Encoding.UTF8.GetBytes(Content)));
            return this;
        }

        public RunsController Controller(string user, string tenant, bool admin = false, bool withStore = true)
        {
            var controller = new RunsController(
                Mock.Of<IAgentRunOrchestrator>(), new InMemoryAgentRegistry([]), Mock.Of<ISystemSettingsStore>(), Runs, Mock.Of<IRunEventBus>(),
                Mock.Of<IAgentRunEventStore>(), new InMemoryChatStore(), Mock.Of<IRunCancellationStore>(), Files.Object, Mock.Of<IAgentRuntime>(),
                NullLogger<RunsController>.Instance, null, withStore ? Artifacts : null);
            var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, user), new(LariClaimTypes.TenantId, tenant) };
            if (admin) claims.AddRange(TestAccess.Administrator());
            controller.ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(claims, "test")) }
            };
            return controller;
        }
    }

    private static string ReadAll(FileStreamResult result)
    {
        using var reader = new StreamReader(result.FileStream);
        return reader.ReadToEnd();
    }

    [Fact]
    public async Task TheOwnerListsAndDownloadsTheRecordedFileAsPlainTextWithTheSameBytes()
    {
        var fixture = await new Fixture().SeedAsync();
        var controller = fixture.Controller("u1", Tenant);

        var list = Assert.IsType<OkObjectResult>(await controller.ListArtifacts(fixture.RunId.Value));
        var entry = Assert.Single(Assert.IsAssignableFrom<IEnumerable<object>>(list.Value));
        Assert.Contains("f1", entry.ToString());
        var download = Assert.IsType<FileStreamResult>(await controller.DownloadArtifact(fixture.RunId.Value, "f1"));

        Assert.Equal(Content, ReadAll(download));
        Assert.Equal("text/plain; charset=utf-8", download.ContentType);
        // A file name (so MVC answers with Content-Disposition: attachment) and a sniffing ban.
        Assert.Equal("report.md", download.FileDownloadName);
        Assert.Equal("nosniff", controller.Response.Headers["X-Content-Type-Options"].ToString());
    }

    [Theory]
    [InlineData("data.json")]
    [InlineData("page.xml")]
    public async Task TheContentTypeIsPlainTextWhateverTheExtension(string name)
    {
        var fixture = await new Fixture().SeedAsync(name);

        var download = Assert.IsType<FileStreamResult>(await fixture.Controller("u1", Tenant).DownloadArtifact(fixture.RunId.Value, "f1"));

        Assert.Equal("text/plain; charset=utf-8", download.ContentType);
        Assert.Equal(name, download.FileDownloadName);
    }

    [Fact]
    public async Task AnotherUserOfTheSameTenantGets404ForTheListAndTheDownload()
    {
        var fixture = await new Fixture().SeedAsync();
        var controller = fixture.Controller("u2", Tenant);

        Assert.IsType<NotFoundResult>(await controller.ListArtifacts(fixture.RunId.Value));
        Assert.IsType<NotFoundResult>(await controller.DownloadArtifact(fixture.RunId.Value, "f1"));
        fixture.Files.Verify(store => store.OpenReadAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<string?>()), Times.Never);
    }

    [Fact]
    public async Task AnyUserOfAnotherTenantGets404EvenAnAdministrator()
    {
        var fixture = await new Fixture().SeedAsync();
        var controller = fixture.Controller("u1", "t2", admin: true);

        Assert.IsType<NotFoundResult>(await controller.ListArtifacts(fixture.RunId.Value));
        Assert.IsType<NotFoundResult>(await controller.DownloadArtifact(fixture.RunId.Value, "f1"));
    }

    [Fact]
    public async Task ATenantAdministratorReadsAnotherUsersArtifactThroughTheRecordedOwner()
    {
        var fixture = await new Fixture().SeedAsync();
        var controller = fixture.Controller("admin", Tenant, admin: true);

        Assert.IsType<OkObjectResult>(await controller.ListArtifacts(fixture.RunId.Value));
        var download = Assert.IsType<FileStreamResult>(await controller.DownloadArtifact(fixture.RunId.Value, "f1"));
        Assert.Equal(Content, ReadAll(download));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("../f1")]
    [InlineData("")]
    public async Task AFileIdThatWasNotRecordedForTheRunIs404(string fileId)
    {
        var fixture = await new Fixture().SeedAsync();

        Assert.IsType<NotFoundResult>(await fixture.Controller("u1", Tenant).DownloadArtifact(fixture.RunId.Value, fileId));
    }

    [Fact]
    public async Task AFileThatExistsInTheStoreButBelongsToAnotherRunIs404()
    {
        var fixture = await new Fixture().SeedAsync();
        var otherRun = AgentRunId.Create();
        await fixture.Runs.CreateAsync(new AgentRun(otherRun, AgentId.Create(), AgentVersionId.Create(), AgentRunState.Completed, "hi", Tenant, DateTimeOffset.UtcNow)
        { UserId = "u1" }, TestContext.Current.CancellationToken);

        // The same owner, the same tenant and a real file id, but never recorded for this run.
        Assert.IsType<NotFoundResult>(await fixture.Controller("u1", Tenant).DownloadArtifact(otherRun.Value, "f1"));
        Assert.Empty(Assert.IsAssignableFrom<IEnumerable<object>>(Assert.IsType<OkObjectResult>(
            await fixture.Controller("u1", Tenant).ListArtifacts(otherRun.Value)).Value));
    }

    [Fact]
    public async Task AnExpiredFileAndAHostWithoutAnArtifactStoreAre404()
    {
        var fixture = await new Fixture().SeedAsync();
        fixture.Files.Setup(store => store.OpenReadAsync("f1", Tenant, "u1", It.IsAny<CancellationToken>(), "s1")).ReturnsAsync((Stream?)null);

        Assert.IsType<NotFoundResult>(await fixture.Controller("u1", Tenant).DownloadArtifact(fixture.RunId.Value, "f1"));
        Assert.IsType<NotFoundResult>(await fixture.Controller("u1", Tenant, withStore: false).ListArtifacts(fixture.RunId.Value));
        Assert.IsType<NotFoundResult>(await fixture.Controller("u1", Tenant).DownloadArtifact(Guid.NewGuid(), "f1"));
    }
}
