using System.Security.Claims;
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
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Lari.AI.Runtime.Runs.Orchestration;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Controllers;

/// <summary>Creating a run for a CLI agent answers 400 when the attachments cannot be accepted, instead of failing the run later.</summary>
public sealed class RunsControllerCliAttachmentTests
{
    private const string Tenant = "t1";
    private static readonly string Exe = OperatingSystem.IsWindows() ? @"C:\Windows\System32\cmd.exe" : "/bin/sh";

    private static (RunsController Controller, AgentDefinition Cli, AgentDefinition Native, InMemoryRunStore Runs) Create(bool attachmentsEnabled)
    {
        var cli = AgentDefinitions.CreateDefault("cli", "d") with
        {
            TenantId = Tenant, ExecutionKind = AgentExecutionKinds.Codex, ExecutionProfileId = "p", ProviderConnectionId = "c", ModelId = "m1"
        };
        var native = AgentDefinitions.CreateDefault("native", "d") with { TenantId = Tenant };
        var registry = new InMemoryAgentRegistry([cli, native]);
        var options = new CliAgentOptions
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
        files.Setup(store => store.AttachToSessionAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string id, string _, string _, string _, CancellationToken _) =>
                new AgentFileReference(id, "notes.txt", "text/plain", "x", 5, 1, DateTimeOffset.UtcNow));
        var orchestrator = new Mock<IAgentRunOrchestrator>();
        orchestrator.Setup(o => o.ProcessRunAsync(It.IsAny<AgentRunId>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(AsyncEnumerable.Empty<AgentRunEvent>());
        var runs = new InMemoryRunStore();
        var controller = new RunsController(
            orchestrator.Object, registry, Mock.Of<ISystemSettingsStore>(), runs, Mock.Of<IRunEventBus>(), Mock.Of<IAgentRunEventStore>(),
            new InMemoryChatStore(), Mock.Of<IRunCancellationStore>(), files.Object, Mock.Of<IAgentRuntime>(),
            NullLogger<RunsController>.Instance, new CliAttachmentPolicy(options));
        var user = new ClaimsPrincipal(new ClaimsIdentity(
        [
            .. TestAccess.Administrator(),

            new Claim(ClaimTypes.NameIdentifier, "u1"),
            new Claim(LariClaimTypes.TenantId, Tenant)
        ], "test"));
        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = user } };
        return (controller, cli, native, runs);
    }

    private static CreateRunRequest Request(AgentDefinition agent, params FileContent[] files) =>
        new(agent.Id.Value, null, "hello", null, files.ToList());

    [Fact]
    public async Task AProfileWithoutAttachmentsAnswers400AndCreatesNoRun()
    {
        var (controller, cli, _, runs) = Create(attachmentsEnabled: false);

        var result = await controller.Create(Request(cli, new FileContent("notes.txt", FileId: "f1")));

        var bad = Assert.IsType<BadRequestObjectResult>(result);
        Assert.Contains("does not accept attachments", bad.Value!.ToString());
        Assert.Empty(await runs.ListStaleByStateAsync(AgentRunState.Created, DateTimeOffset.UtcNow.AddDays(1), null, 10, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task InlineContentForACliAgentAnswers400()
    {
        var (controller, cli, _, _) = Create(attachmentsEnabled: true);

        var result = await controller.Create(Request(cli, new FileContent("notes.txt", Content: "inline")));

        Assert.Contains("Upload the file", Assert.IsType<BadRequestObjectResult>(result).Value!.ToString());
    }

    [Fact]
    public async Task AnEnabledProfileAndANativeAgentAreUnchanged()
    {
        var (controller, cli, native, _) = Create(attachmentsEnabled: true);

        Assert.IsType<OkObjectResult>(await controller.Create(Request(cli, new FileContent("notes.txt", FileId: "f1"))));
        Assert.IsType<OkObjectResult>(await controller.Create(Request(native, new FileContent("notes.txt", FileId: "f1"))));
    }
}
