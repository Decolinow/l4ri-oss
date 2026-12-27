using System.Security.Claims;
using System.Text;
using Lari.AI.Api.Controllers;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Core.UserMedia.Domain;
using Lari.AI.Runtime.Agents.Execution.Cli;
using Lari.AI.Runtime.Agents.Files;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Conversations.Infrastructure.InMemory;
using Lari.AI.Runtime.Runs.Application;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Lari.AI.Runtime.Runs.Orchestration;
using Lari.AI.Storage.Application;
using Lari.AI.Storage.Configuration;
using Lari.AI.Storage.Domain;
using Lari.AI.Storage.Infrastructure;
using Lari.AI.Storage.Ports;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Controllers;

/// <summary>
/// <c>mediaIds</c> on run creation: every id must be the caller's, in the caller's tenant, available and not expired (400 otherwise, the
/// same answer for another user's id and an unknown one), the list is bounded and deduplicated, an image alone is a valid message, nothing
/// is written for a refused request, and the run keeps references without bytes.
/// </summary>
public sealed class RunsControllerMediaTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private const string Tenant = "t1";
    private static readonly DateTimeOffset Start = new(2026, 12, 12, 10, 0, 0, TimeSpan.Zero);

    private sealed class Clock : TimeProvider
    {
        private DateTimeOffset _now = Start;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan by) => _now += by;
    }

    private sealed class MemoryStorage : IObjectStorage
    {
        private readonly Dictionary<string, StoredObject> _objects = [];
        public string ProviderName => "storage-memory";
        public Task<string> PutAsync(StoredObject obj, CancellationToken cancellationToken = default) { _objects[obj.Key] = obj; return Task.FromResult(obj.Key); }
        public Task<StoredObject?> GetAsync(string key, CancellationToken cancellationToken = default) => Task.FromResult(_objects.GetValueOrDefault(key));
        public Task<bool> DeleteAsync(string key, CancellationToken cancellationToken = default) => Task.FromResult(_objects.Remove(key));
        public Task<bool> ExistsAsync(string key, CancellationToken cancellationToken = default) => Task.FromResult(_objects.ContainsKey(key));
        public Task<IReadOnlyCollection<string>> ListAsync(string? prefix = null, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyCollection<string>>(_objects.Keys.ToArray());
    }

    private sealed class Resolver(IObjectStorage storage) : IStorageUsageResolver
    {
        public Task<IObjectStorage> ResolveAsync(string usage, string tenantId, CancellationToken cancellationToken = default) => Task.FromResult(storage);
    }

    private sealed class World
    {
        public Clock Clock { get; } = new();
        public InMemoryRunStore Runs { get; } = new();
        public InMemoryChatStore Sessions { get; } = new();
        public ObjectStorageUserMediaStore Media { get; }
        public AgentDefinition Native { get; } = AgentDefinitions.CreateDefault("native", "d") with { TenantId = Tenant };
        public AgentDefinition Cli { get; } = AgentDefinitions.CreateDefault("cli", "d") with
        {
            TenantId = Tenant, ExecutionKind = AgentExecutionKinds.Codex, ExecutionProfileId = "p", ProviderConnectionId = "c", ModelId = "m1"
        };

        public World()
        {
            Media = new ObjectStorageUserMediaStore(
                new Resolver(new MemoryStorage()), new InMemoryUserMediaRecordStore(), new UserMediaOptions(),
                new HmacUserMediaTokenProtector(Encoding.UTF8.GetBytes("0123456789abcdef0123456789abcdef")), Clock);
        }

        public Task<UserMediaRecord> PutAsync(string tenant = Tenant, string owner = "u1", string contentType = "image/png", int? width = 640, int? height = 480)
            => Media.PutAsync(tenant, owner, new UserMediaPutRequest(contentType, 4, "chat-upload", Width: width, Height: height), new MemoryStream([1, 2, 3, 4]), Ct);

        public RunsController Controller(bool withStore = true)
        {
            var orchestrator = new Mock<IAgentRunOrchestrator>();
            orchestrator.Setup(o => o.ProcessRunAsync(It.IsAny<AgentRunId>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Returns(AsyncEnumerable.Empty<AgentRunEvent>());
            var files = new Mock<IAgentFileStore>();
            var controller = new RunsController(
                orchestrator.Object, new InMemoryAgentRegistry([Native, Cli]), Mock.Of<ISystemSettingsStore>(), Runs, Mock.Of<IRunEventBus>(),
                Mock.Of<IAgentRunEventStore>(), Sessions, Mock.Of<IRunCancellationStore>(), files.Object, Mock.Of<IAgentRuntime>(),
                NullLogger<RunsController>.Instance, new CliAttachmentPolicy(new CliAgentOptions()), userMedia: withStore ? Media : null);
            var user = new ClaimsPrincipal(new ClaimsIdentity(
            [
                .. TestAccess.Administrator(),
                new Claim(ClaimTypes.NameIdentifier, "u1"),
                new Claim(LariClaimTypes.TenantId, Tenant)
            ], "test"));
            controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = user } };
            return controller;
        }

        public async Task<int> RunCountAsync()
            => (await Runs.ListStaleByStateAsync(AgentRunState.Created, DateTimeOffset.UtcNow.AddDays(1), null, 100, Ct)).Count;
    }

    private static CreateRunRequest Request(AgentDefinition agent, string input = "what is this?", params string[] mediaIds)
        => new(agent.Id.Value, null, input, null, MediaIds: mediaIds.ToList());

    private static string Code(IActionResult result)
    {
        var value = Assert.IsType<BadRequestObjectResult>(result).Value!;
        return (string)value.GetType().GetProperty("code")!.GetValue(value)!;
    }

    [Fact]
    public async Task TheCallersImageBecomesAReferenceOnTheRun_WithoutBytes()
    {
        var world = new World();
        var media = await world.PutAsync();

        var result = await world.Controller().Create(Request(world.Native, "describe", media.MediaId));

        var ok = Assert.IsType<OkObjectResult>(result);
        var runId = (Guid)ok.Value!.GetType().GetProperty("RunId")!.GetValue(ok.Value)!;
        var run = await world.Runs.GetAsync(new AgentRunId(runId), Tenant, Ct);
        var reference = Assert.Single(run!.MediaReferences);
        Assert.Equal(new MediaReference(media.MediaId, "image", "image/png", 4, 640, 480, media.ExpiresAt), reference);
        // The run input is what the person wrote; the reference is not pasted into it.
        Assert.Equal("describe", run.Input);
        Assert.DoesNotContain(media.MediaId, run.Input, StringComparison.Ordinal);
        var lookup = new RunStoreMediaReferences(world.Runs);
        Assert.Equal(reference, await lookup.FindAsync(Tenant, run.Id, media.MediaId, Ct));
        Assert.Null(await lookup.FindAsync("t2", run.Id, media.MediaId, Ct));
        Assert.Null(await lookup.FindAsync(Tenant, run.Id, "other", Ct));
    }

    [Fact]
    public async Task AnotherUsersImage_AnotherTenantsImage_AndAnUnknownIdAreTheSame400()
    {
        var world = new World();
        var others = await world.PutAsync(owner: "bob");
        var otherTenant = await world.PutAsync(tenant: "t2");

        foreach (var id in new[] { others.MediaId, otherTenant.MediaId, "0123456789abcdef0123456789abcdef", "", "  " })
        {
            Assert.Equal("media_not_found", Code(await world.Controller().Create(Request(world.Native, "x", id))));
        }

        Assert.Equal(0, await world.RunCountAsync());
        Assert.Empty(await world.Sessions.ListAsync(Tenant, "u1", cancellationToken: Ct));
    }

    [Fact]
    public async Task AnExpiredOrDeletedImageIsRefused_AndOneThatIsStillAvailableIsNot()
    {
        var world = new World();
        var expiring = await world.PutAsync();
        var deleted = await world.PutAsync();
        await world.Media.DeleteAsync(Tenant, "u1", deleted.MediaId, Ct);

        Assert.Equal("media_not_available", Code(await world.Controller().Create(Request(world.Native, "x", deleted.MediaId))));
        Assert.IsType<OkObjectResult>(await world.Controller().Create(Request(world.Native, "x", expiring.MediaId)));
        world.Clock.Advance(TimeSpan.FromDays(8));
        Assert.Equal("media_not_available", Code(await world.Controller().Create(Request(world.Native, "x", expiring.MediaId))));
    }

    [Fact]
    public async Task OneBadIdRefusesTheWholeRequest_AndNoRunOrSessionIsLeftBehind()
    {
        var world = new World();
        var good = await world.PutAsync();

        Assert.Equal("media_not_found", Code(await world.Controller().Create(Request(world.Native, "x", good.MediaId, "nope"))));

        Assert.Equal(0, await world.RunCountAsync());
        Assert.Empty(await world.Sessions.ListAsync(Tenant, "u1", cancellationToken: Ct));
    }

    [Fact]
    public async Task AtMostFourDistinctIds_AndARepeatedIdCountsOnce()
    {
        var world = new World();
        var ids = new List<string>();
        for (var i = 0; i < 5; i++)
        {
            ids.Add((await world.PutAsync()).MediaId);
        }

        Assert.Equal("media_limit_exceeded", Code(await world.Controller().Create(Request(world.Native, "x", ids.ToArray()))));
        var four = await world.Controller().Create(Request(world.Native, "x", ids[0], ids[0], ids[1], ids[2], ids[3]));
        var ok = Assert.IsType<OkObjectResult>(four);
        var runId = (Guid)ok.Value!.GetType().GetProperty("RunId")!.GetValue(ok.Value)!;
        Assert.Equal(4, (await world.Runs.GetAsync(new AgentRunId(runId), Tenant, Ct))!.MediaReferences.Count);
    }

    [Fact]
    public async Task AnImageAloneIsAValidMessage_ButNothingAtAllIsNot()
    {
        var world = new World();
        var media = await world.PutAsync();

        Assert.IsType<OkObjectResult>(await world.Controller().Create(Request(world.Native, "", media.MediaId)));
        Assert.IsType<BadRequestObjectResult>(await world.Controller().Create(Request(world.Native, "")));
    }

    [Fact]
    public async Task WithoutTheStore_MediaIdsAreRefusedClearly_AndRequestsWithoutThemAreUnchanged()
    {
        var world = new World();
        var media = await world.PutAsync();

        Assert.Equal("media_not_configured", Code(await world.Controller(withStore: false).Create(Request(world.Native, "x", media.MediaId))));
        Assert.IsType<OkObjectResult>(await world.Controller(withStore: false).Create(Request(world.Native, "x")));
    }

    [Fact]
    public async Task AnExternalCliAgentRefusesMedia_InsteadOfIgnoringIt()
    {
        var world = new World();
        var media = await world.PutAsync();

        Assert.Equal("media_not_supported", Code(await world.Controller().Create(Request(world.Cli, "x", media.MediaId))));
        Assert.Equal(0, await world.RunCountAsync());
    }

    [Fact]
    public async Task AVideoReferenceHasNoDimensionsAndTheKindOfItsType()
    {
        var world = new World();
        var video = await world.PutAsync(contentType: "video/mp4", width: null, height: null);
        var tricky = await world.PutAsync(contentType: "video/mp4", width: 100, height: 100);

        var reference = MediaReference.From(video);
        var withStrayDimensions = MediaReference.From(tricky);

        Assert.Equal(("video", null, null), (reference.Kind, reference.Width, reference.Height));
        Assert.Null(withStrayDimensions.Width);
        Assert.Equal("file", MediaReference.KindOf("application/pdf"));
        Assert.Equal("audio", MediaReference.KindOf("AUDIO/mpeg"));
        Assert.Equal("file", MediaReference.KindOf(null));
    }

    [Fact]
    public async Task ADelegatedChildAnswersWithTheReferencesOfTheRunAtTheTopOfItsTree()
    {
        var world = new World();
        var media = await world.PutAsync();
        var rootId = new AgentRunId(Guid.NewGuid());
        var childId = new AgentRunId(Guid.NewGuid());
        var reference = MediaReference.From(media);
        await world.Runs.CreateAsync(new AgentRun(rootId, world.Native.Id, world.Native.VersionId, AgentRunState.Running, "x", Tenant, Start) { MediaReferences = [reference] }, Ct);
        await world.Runs.CreateAsync(new AgentRun(childId, world.Native.Id, world.Native.VersionId, AgentRunState.Running, "y", Tenant, Start) { RootRunId = rootId, ParentRunId = rootId }, Ct);

        var found = await new RunStoreMediaReferences(world.Runs).FindAsync(Tenant, childId, media.MediaId, Ct);

        Assert.Equal(reference, found);
    }

    [Fact]
    public void TheBlockListsReferencesOnly_AndIsEmptyWithoutMedia()
    {
        var reference = new MediaReference("abc123", "image", "image/png", 4096, 640, 480, Start.AddDays(7));

        var block = MediaReferenceBlock.Format([reference]);

        Assert.StartsWith(MediaReferenceBlock.Header, block, StringComparison.Ordinal);
        Assert.EndsWith(MediaReferenceBlock.Footer, block, StringComparison.Ordinal);
        Assert.Contains("MediaId: abc123", block, StringComparison.Ordinal);
        Assert.Contains("Dimensions: 640x480", block, StringComparison.Ordinal);
        Assert.Contains("Size: 4096 bytes", block, StringComparison.Ordinal);
        Assert.Contains("Expires: 2026-12-19T10:00:00Z", block, StringComparison.Ordinal);
        Assert.Equal(string.Empty, MediaReferenceBlock.Format([]));
    }
}
