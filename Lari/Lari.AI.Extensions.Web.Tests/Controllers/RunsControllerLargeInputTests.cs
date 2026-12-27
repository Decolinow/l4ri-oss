using System.Security.Claims;
using System.Text.Json;
using Lari.AI.Api.Controllers;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Runtime.Agents.Execution.Cli;
using Lari.AI.Runtime.Agents.Files;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Conversations.Infrastructure.InMemory;
using Lari.AI.Runtime.Conversations.LargeInput;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Lari.AI.Runtime.Runs.Orchestration;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Controllers;

/// <summary>
/// What <see cref="RunsController"/> does with a long chat message when something goes wrong, and for external CLI agents: no
/// file, session or run is left behind by a request that is refused, a failing store answers with its own JSON error, and the CLI
/// gets the file as an attachment only when it can.
/// </summary>
public sealed class RunsControllerLargeInputTests
{
    private const string Tenant = "t1";
    private const string User = "u1";
    private static readonly string Exe = OperatingSystem.IsWindows() ? @"C:\Windows\System32\cmd.exe" : "/bin/sh";
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private static readonly ChatInputOptions Options = new()
    {
        InlineInputCharacters = 2_000, PreviewCharacters = 300, MaxInputCharacters = 100_000
    };

    private static string Long(char fill = 'x') => string.Concat(Enumerable.Range(0, 400).Select(index => $"{fill} line {index:D4} of a long message\n"));

    private sealed class Harness
    {
        public required RunsController Controller { get; init; }
        public required AgentDefinition Native { get; init; }
        public required AgentDefinition Cli { get; init; }
        public required InMemoryChatStore Chat { get; init; }
        public required InMemoryRunStore Runs { get; init; }
        public required Mock<IAgentFileStore> Files { get; init; }
        public required ILargeInputStore Store { get; init; }
        public required string Root { get; init; }

        public IEnumerable<string> SavedFiles => Directory.Exists(Root)
            ? Directory.EnumerateFiles(Root, "*.*", SearchOption.AllDirectories)
                .Where(file => file.Contains("chat-input", StringComparison.Ordinal) && !file.EndsWith("activity.json", StringComparison.Ordinal))
            : [];

        public async Task<int> SessionCountAsync() => (await Chat.ListAsync(Tenant, User, cancellationToken: TestContext.Current.CancellationToken)).Count;
    }

    private static Harness Create(
        bool attachmentsEnabled = true,
        Func<LocalLargeInputStore, ILargeInputStore>? wrapStore = null,
        IRunStore? runStore = null,
        ChatInputOptions? options = null,
        Action<Mock<IAgentFileStore>>? configureFiles = null)
    {
        var effective = options ?? Options;
        var root = Path.Combine(Path.GetTempPath(), "l4ri-runs-large-input", Guid.NewGuid().ToString("N"));
        var workspace = new LocalAgentWorkspaceDirectory(root);
        var local = new LocalLargeInputStore(workspace, effective);
        var store = wrapStore?.Invoke(local) ?? local;
        var cli = AgentDefinitions.CreateDefault("cli", "d") with
        {
            TenantId = Tenant, ExecutionKind = AgentExecutionKinds.Codex, ExecutionProfileId = "p", ProviderConnectionId = "c", ModelId = "m1"
        };
        var native = AgentDefinitions.CreateDefault("native", "d") with { TenantId = Tenant };
        var cliOptions = new CliAgentOptions
        {
            Enabled = true,
            Profiles =
            [
                new CliProfileOptions
                {
                    Id = "p", TenantId = Tenant, ExecutionKind = AgentExecutionKinds.Codex, Executable = Exe,
                    Connections = [new CliConnectionOptions { Id = "c", Provider = "openai", ApiKey = "k", Models = ["m1"] }],
                    Workspace = new CliWorkspaceOptions { Enabled = true },
                    Attachments = new CliAttachmentOptions { Enabled = attachmentsEnabled }
                }
            ]
        };
        var files = new Mock<IAgentFileStore>();
        files.Setup(f => f.AttachToSessionAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string id, string _, string _, string _, CancellationToken _) =>
                new AgentFileReference(id, "notes.txt", "text/plain", "x", 5, 1, DateTimeOffset.UtcNow));
        files.Setup(f => f.SaveAsync(It.IsAny<Stream>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AgentFileReference("upload-1", "message.txt", "text/plain", "x", 5, 1, DateTimeOffset.UtcNow));
        configureFiles?.Invoke(files);
        var orchestrator = new Mock<IAgentRunOrchestrator>();
        orchestrator.Setup(o => o.ProcessRunAsync(It.IsAny<AgentRunId>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(AsyncEnumerable.Empty<AgentRunEvent>());
        var runs = new InMemoryRunStore();
        var chat = new InMemoryChatStore();
        var controller = new RunsController(
            orchestrator.Object, new InMemoryAgentRegistry([cli, native]), Mock.Of<ISystemSettingsStore>(), runStore ?? runs,
            Mock.Of<IRunEventBus>(), Mock.Of<IAgentRunEventStore>(), chat, Mock.Of<IRunCancellationStore>(), files.Object,
            Mock.Of<IAgentRuntime>(), NullLogger<RunsController>.Instance, new CliAttachmentPolicy(cliOptions), null, effective,
            new LargeInputIntake(effective, store));
        var user = new ClaimsPrincipal(new ClaimsIdentity(
        [
            .. TestAccess.Administrator(),

            new Claim(ClaimTypes.NameIdentifier, User),
            new Claim(LariClaimTypes.TenantId, Tenant)
        ], "test"));
        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = user } };
        return new Harness { Controller = controller, Native = native, Cli = cli, Chat = chat, Runs = runs, Files = files, Store = store, Root = root };
    }

    private static CreateRunRequest Request(AgentDefinition agent, string input, Guid? sessionId = null, params FileContent[] files)
        => new(agent.Id.Value, null, input, sessionId, files.Length == 0 ? null : files.ToList());

    private static JsonElement Body(IActionResult result)
        => JsonSerializer.SerializeToElement(Assert.IsType<ObjectResult>(result, exactMatch: false).Value, Web);

    private async Task<AgentRun> RunOfAsync(Harness harness, IActionResult result)
    {
        var body = Body(result);
        return (await harness.Runs.GetAsync(new AgentRunId(body.GetProperty("runId").GetGuid()), Tenant, TestContext.Current.CancellationToken))!;
    }

    // ---- the response -----------------------------------------------------------------------------------------------

    [Fact]
    public async Task TheResponse_CarriesTheHostThresholdAndWhatBecameOfALongMessage()
    {
        var harness = Create();

        var shortBody = Body(await harness.Controller.Create(Request(harness.Native, "hello")));
        var longBody = Body(await harness.Controller.Create(Request(harness.Native, Long())));

        Assert.Equal(2_000, shortBody.GetProperty("inlineInputCharacters").GetInt32());
        Assert.Equal(JsonValueKind.Null, shortBody.GetProperty("largeInput").ValueKind);
        var large = longBody.GetProperty("largeInput");
        Assert.Equal("File", large.GetProperty("delivery").GetString());
        Assert.StartsWith("message-", large.GetProperty("fileName").GetString(), StringComparison.Ordinal);
        Assert.Equal(Long().Length, large.GetProperty("characters").GetInt64());
        Assert.Equal(400, large.GetProperty("lines").GetInt64());
        Assert.Equal(300, large.GetProperty("previewCharacters").GetInt32());
        Assert.Equal(2_000, longBody.GetProperty("inlineInputCharacters").GetInt32());
    }

    // ---- nothing is left behind by a refused request -----------------------------------------------------------------

    [Fact]
    public async Task AnUnknownAttachment_Answers400_AndLeavesNoSavedFileAndNoSession()
    {
        var harness = Create(configureFiles: files => files
            .Setup(f => f.AttachToSessionAsync("missing", It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((AgentFileReference?)null));

        var result = await harness.Controller.Create(Request(harness.Native, Long(), null, new FileContent("gone.txt", FileId: "missing")));

        Assert.IsType<BadRequestObjectResult>(result);
        Assert.Empty(harness.SavedFiles);
        Assert.Equal(0, await harness.SessionCountAsync());
    }

    [Fact]
    public async Task ARefusedRequestForANewSession_DetachesTheUploadsItHadAttached()
    {
        var harness = Create(configureFiles: files => files
            .Setup(f => f.AttachToSessionAsync("missing", It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((AgentFileReference?)null));

        var result = await harness.Controller.Create(Request(
            harness.Native, "hello", null, new FileContent("notes.txt", FileId: "upload-a"), new FileContent("gone.txt", FileId: "missing")));

        Assert.IsType<BadRequestObjectResult>(result);
        harness.Files.Verify(f => f.DetachFromSessionAsync("upload-a", Tenant, User, It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
        harness.Files.Verify(f => f.DetachFromSessionAsync("missing", It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task AnAcceptedRequest_DetachesNothing()
    {
        var harness = Create();

        Assert.IsType<OkObjectResult>(await harness.Controller.Create(Request(harness.Native, "hello", null, new FileContent("notes.txt", FileId: "upload-a"))));

        harness.Files.Verify(f => f.DetachFromSessionAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ARunStoreThatFailsAfterACliCopyWasStaged_RemovesTheCopy_AndDetachesTheUpload()
    {
        var failing = new Mock<IRunStore>();
        failing.Setup(store => store.CreateAsync(It.IsAny<AgentRun>(), It.IsAny<CancellationToken>())).Throws(new InvalidOperationException("run store down"));
        var harness = Create(runStore: failing.Object);

        await Assert.ThrowsAsync<InvalidOperationException>(() => harness.Controller.Create(Request(
            harness.Cli, Long(), null, new FileContent("notes.txt", FileId: "upload-a"))));

        harness.Files.Verify(f => f.DetachFromSessionAsync("upload-a", Tenant, User, It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
        harness.Files.Verify(f => f.DeleteAsync("upload-1", Tenant, User, It.IsAny<CancellationToken>(), It.IsNotNull<string>()), Times.Once);
    }

    [Fact]
    public async Task AnUnknownAttachmentAfterALongInlineAttachment_RemovesTheFileTheInlineOneSaved()
    {
        var harness = Create(configureFiles: files => files
            .Setup(f => f.AttachToSessionAsync("missing", It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((AgentFileReference?)null));

        var result = await harness.Controller.Create(Request(
            harness.Native, "hello", null, new FileContent("data.csv", Content: Long()), new FileContent("gone.txt", FileId: "missing")));

        Assert.IsType<BadRequestObjectResult>(result);
        Assert.Empty(harness.SavedFiles);
        Assert.Equal(0, await harness.SessionCountAsync());
    }

    [Fact]
    public async Task ARunStoreThatFails_LeavesNoSavedFileAndNoNewSession_AndTheErrorStillReachesTheCaller()
    {
        var failing = new Mock<IRunStore>();
        failing.Setup(store => store.CreateAsync(It.IsAny<AgentRun>(), It.IsAny<CancellationToken>())).Throws(new InvalidOperationException("run store down"));
        var harness = Create(runStore: failing.Object);

        await Assert.ThrowsAsync<InvalidOperationException>(() => harness.Controller.Create(Request(harness.Native, Long())));

        Assert.Empty(harness.SavedFiles);
        Assert.Equal(0, await harness.SessionCountAsync());
    }

    [Fact]
    public async Task ARunStoreThatFailsInAnExistingSession_RemovesOnlyTheFileOfThatRequest()
    {
        var ct = TestContext.Current.CancellationToken;
        var fail = false;
        var runStore = new Mock<IRunStore>();
        runStore.Setup(store => store.CreateAsync(It.IsAny<AgentRun>(), It.IsAny<CancellationToken>()))
            .Returns(() => fail ? throw new InvalidOperationException("run store down") : ValueTask.CompletedTask);
        runStore.Setup(store => store.ListByStateAsync(It.IsAny<string>(), It.IsAny<AgentRunState>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        var harness = Create(runStore: runStore.Object);
        var first = Body(await harness.Controller.Create(Request(harness.Native, Long('a'))));
        var sessionId = first.GetProperty("sessionId").GetGuid();
        var before = harness.SavedFiles.OrderBy(file => file).ToArray();
        Assert.NotEmpty(before);

        fail = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => harness.Controller.Create(Request(harness.Native, Long('b'), sessionId)));

        Assert.Equal(before, harness.SavedFiles.OrderBy(file => file).ToArray());
        Assert.NotNull(await harness.Chat.GetAsync(sessionId, Tenant, ct));
    }

    [Fact]
    public async Task AStoreThatFailsOnTheMessage_Answers503WithItsCode_RemovesTheInlineAttachmentFile_AndLeavesNoSession()
    {
        var harness = Create(wrapStore: local => new FlakyStore(local) { FailSaveNumber = 2 });

        var result = await harness.Controller.Create(Request(harness.Native, Long('m'), null, new FileContent("data.csv", Content: Long('d'))));

        var response = Assert.IsAssignableFrom<ObjectResult>(result);
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, response.StatusCode);
        Assert.Equal("large_input_unavailable", Body(result).GetProperty("code").GetString());
        Assert.Empty(harness.SavedFiles);
        Assert.Equal(0, await harness.SessionCountAsync());
    }

    [Fact]
    public async Task AFailingTouchOfTheSession_DoesNotFailAnOrdinarySend_OrALongOne()
    {
        var harness = Create(wrapStore: local => new FlakyStore(local) { FailTouch = true });

        Assert.IsType<OkObjectResult>(await harness.Controller.Create(Request(harness.Native, "hello")));
        Assert.IsType<OkObjectResult>(await harness.Controller.Create(Request(harness.Native, Long())));
    }

    [Fact]
    public async Task ACapThatIsReached_Answers413WithTheCodeAndTheNamedCap_AndWritesNothingForThatRequest()
    {
        var harness = Create(options: new ChatInputOptions
        {
            InlineInputCharacters = 2_000, PreviewCharacters = 300, MaxInputCharacters = 100_000, MaxLargeInputFilesPerSession = 1
        });
        var first = Body(await harness.Controller.Create(Request(harness.Native, Long('a'))));
        var sessionId = first.GetProperty("sessionId").GetGuid();
        // The first run is over: a conversation that is still busy refuses the second message for that reason instead.
        await harness.Runs.UpdateStateAsync(
            new AgentRunId(first.GetProperty("runId").GetGuid()), AgentRunState.Cancelled, TestContext.Current.CancellationToken);
        var before = harness.SavedFiles.OrderBy(file => file).ToArray();

        var second = await harness.Controller.Create(Request(harness.Native, Long('b'), sessionId));

        var response = Assert.IsAssignableFrom<ObjectResult>(second);
        Assert.Equal(StatusCodes.Status413PayloadTooLarge, response.StatusCode);
        var body = Body(second);
        Assert.Equal("large_input_quota_exceeded", body.GetProperty("code").GetString());
        Assert.Equal("Lari:Chat:MaxLargeInputFilesPerSession", body.GetProperty("cap").GetString());
        Assert.Equal(1, body.GetProperty("limit").GetInt64());
        Assert.Contains("MaxLargeInputFilesPerSession", body.GetProperty("message").GetString(), StringComparison.Ordinal);
        Assert.Equal(before, harness.SavedFiles.OrderBy(file => file).ToArray());
    }

    [Fact]
    public async Task AnOversizedInlineAttachment_Answers413InputTooLarge_BeforeAnythingIsSaved()
    {
        var harness = Create();

        var result = await harness.Controller.Create(Request(
            harness.Native, "hello", null, new FileContent("huge.txt", Content: new string('x', 100_001))));

        Assert.Equal(StatusCodes.Status413PayloadTooLarge, Assert.IsAssignableFrom<ObjectResult>(result).StatusCode);
        var body = Body(result);
        Assert.Equal("input_too_large", body.GetProperty("code").GetString());
        Assert.Contains("huge.txt", body.GetProperty("message").GetString(), StringComparison.Ordinal);
        Assert.Empty(harness.SavedFiles);
        Assert.Equal(0, await harness.SessionCountAsync());
    }

    [Fact]
    public async Task TwoSimultaneousLongSends_BothSucceed_EachWithItsOwnFile()
    {
        var harness = Create();

        var results = await Task.WhenAll(
            Enumerable.Range(0, 8).Select(index => harness.Controller.Create(Request(harness.Native, Long((char)('a' + index))))));

        Assert.All(results, result => Assert.IsType<OkObjectResult>(result));
        Assert.Equal(8, harness.SavedFiles.Count(file => file.EndsWith(".txt", StringComparison.Ordinal)));
        Assert.Equal(8, await harness.SessionCountAsync());
    }

    // ---- external CLI agents ----------------------------------------------------------------------------------------

    [Fact]
    public async Task ACliAgentWhoseProfileAcceptsAttachments_GetsTheSavedTextAsAnAttachment()
    {
        var harness = Create(attachmentsEnabled: true);
        string? uploaded = null;
        harness.Files.Setup(f => f.SaveAsync(It.IsAny<Stream>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback((Stream stream, string _, string _, string _, string _, CancellationToken _) =>
            {
                using var reader = new StreamReader(stream);
                uploaded = reader.ReadToEnd();
            })
            .ReturnsAsync(new AgentFileReference("upload-1", "message.txt", "text/plain", "x", 5, 1, DateTimeOffset.UtcNow));
        var text = Long();

        var result = await harness.Controller.Create(Request(harness.Cli, text));

        var run = await RunOfAsync(harness, result);
        Assert.Contains("Delivery: CliAttachment", run.Input, StringComparison.Ordinal);
        Assert.DoesNotContain("Path for read_file", run.Input, StringComparison.Ordinal);
        Assert.Equal(["upload-1"], run.AttachmentFileIds);
        Assert.Equal(text, uploaded);
        Assert.Equal("CliAttachment", Body(result).GetProperty("largeInput").GetProperty("delivery").GetString());
        Assert.NotEmpty(harness.SavedFiles);
    }

    [Fact]
    public async Task ACliAgentWhoseProfileRefusesAttachments_GetsThePreviewOnly_AndNothingIsUploaded()
    {
        var harness = Create(attachmentsEnabled: false);

        var result = await harness.Controller.Create(Request(harness.Cli, Long()));

        var run = await RunOfAsync(harness, result);
        Assert.Contains("Delivery: PreviewOnly", run.Input, StringComparison.Ordinal);
        Assert.Empty(run.AttachmentFileIds);
        Assert.Equal("PreviewOnly", Body(result).GetProperty("largeInput").GetProperty("delivery").GetString());
        harness.Files.Verify(f => f.SaveAsync(It.IsAny<Stream>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ACliAgent_WhenTheUploadCannotBeAttached_GetsThePreviewOnly_AndTheUploadIsRemoved()
    {
        var harness = Create(configureFiles: files => files
            .Setup(f => f.AttachToSessionAsync("upload-1", It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((AgentFileReference?)null));

        var result = await harness.Controller.Create(Request(harness.Cli, Long()));

        var run = await RunOfAsync(harness, result);
        Assert.Contains("Delivery: PreviewOnly", run.Input, StringComparison.Ordinal);
        Assert.Empty(run.AttachmentFileIds);
        harness.Files.Verify(f => f.DeleteAsync("upload-1", Tenant, User, It.IsAny<CancellationToken>(), It.IsAny<string?>()), Times.Once);
    }

    [Fact]
    public async Task ACliAgent_WhenTheUploadThrows_StillStartsWithThePreviewOnly()
    {
        var harness = Create(configureFiles: files => files
            .Setup(f => f.SaveAsync(It.IsAny<Stream>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new IOException("disk full")));

        var result = await harness.Controller.Create(Request(harness.Cli, Long()));

        Assert.Contains("Delivery: PreviewOnly", (await RunOfAsync(harness, result)).Input, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ALongInlineTextForACliAgent_IsRefusedWithAClearMessage_WhenTheHostHasNoAttachmentPolicy()
    {
        var harness = Create();
        var controller = new RunsController(
            Mock.Of<IAgentRunOrchestrator>(), new InMemoryAgentRegistry([harness.Cli]), Mock.Of<ISystemSettingsStore>(), harness.Runs,
            Mock.Of<IRunEventBus>(), Mock.Of<IAgentRunEventStore>(), harness.Chat, Mock.Of<IRunCancellationStore>(), harness.Files.Object,
            Mock.Of<IAgentRuntime>(), NullLogger<RunsController>.Instance, null, null, Options, new LargeInputIntake(Options, harness.Store))
        {
            ControllerContext = harness.Controller.ControllerContext
        };

        var result = await controller.Create(Request(harness.Cli, "hello", null, new FileContent("data.csv", Content: Long())));

        var bad = Assert.IsType<BadRequestObjectResult>(result);
        Assert.Contains("data.csv", bad.Value!.ToString(), StringComparison.Ordinal);
        Assert.Empty(harness.SavedFiles);
    }

    /// <summary>A store that fails on demand and otherwise behaves like the real one.</summary>
    private sealed class FlakyStore(LocalLargeInputStore inner) : ILargeInputStore
    {
        private int _saves;

        public int FailSaveNumber { get; init; }

        public bool FailTouch { get; init; }

        public Task<SavedLargeInput> SaveAsync(string text, string tenantId, string userId, string sessionId, CancellationToken cancellationToken = default)
            => ++_saves == FailSaveNumber
                ? throw new IOException("the disk is full")
                : inner.SaveAsync(text, tenantId, userId, sessionId, cancellationToken);

        public Task<LargeInputContent?> ReadAsync(string fileId, string tenantId, string userId, string sessionId, CancellationToken cancellationToken = default)
            => inner.ReadAsync(fileId, tenantId, userId, sessionId, cancellationToken);

        public Task<bool> ExistsAsync(string fileId, string tenantId, string userId, string sessionId, CancellationToken cancellationToken = default)
            => inner.ExistsAsync(fileId, tenantId, userId, sessionId, cancellationToken);

        public Task<bool> DeleteAsync(string fileId, string tenantId, string userId, string sessionId, CancellationToken cancellationToken = default)
            => inner.DeleteAsync(fileId, tenantId, userId, sessionId, cancellationToken);

        public Task TouchSessionAsync(string tenantId, string userId, string sessionId, CancellationToken cancellationToken = default)
            => FailTouch ? throw new IOException("cannot write the activity file") : inner.TouchSessionAsync(tenantId, userId, sessionId, cancellationToken);

        public Task<int> DeleteSessionAsync(string tenantId, string userId, string sessionId, CancellationToken cancellationToken = default)
            => inner.DeleteSessionAsync(tenantId, userId, sessionId, cancellationToken);

        public Task<int> CleanupExpiredAsync(CancellationToken cancellationToken = default) => inner.CleanupExpiredAsync(cancellationToken);
    }
}
