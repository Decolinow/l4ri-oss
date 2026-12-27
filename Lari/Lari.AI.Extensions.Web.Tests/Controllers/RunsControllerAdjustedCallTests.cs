using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Agents.Ports;
using System.Security.Claims;
using Lari.AI.Api.Controllers;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Runtime.Agents.Execution.Cli;
using Lari.AI.Runtime.Agents.Files;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Conversations.Infrastructure.InMemory;
using Lari.AI.Runtime.Runs.Application;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Lari.AI.Runtime.Runs.Orchestration;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Controllers;

/// <summary>
/// A change to a declined call: the run keeps what the person wrote as its input and preview, the model is told about the call from
/// what the server recorded, and another user's call is refused.
/// </summary>
public sealed class RunsControllerAdjustedCallTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private const string Tenant = "t1";

    private readonly InMemoryRunStore _runs = new();
    private readonly Guid _declinedRun = Guid.NewGuid();
    private readonly AgentDefinition _agent = AgentDefinitions.CreateDefault("native", "d") with { TenantId = Tenant };

    private async Task<RunsController> ControllerAsync(string declinedOwner)
    {
        var runId = new AgentRunId(_declinedRun);
        await _runs.CreateAsync(new AgentRun(runId, _agent.Id, _agent.VersionId, AgentRunState.Completed, "delegated", Tenant, DateTimeOffset.UtcNow)
        {
            UserId = declinedOwner
        }, Ct);
        var events = new Mock<IAgentRunEventStore>();
        events.Setup(e => e.GetByRunAsync(Tenant, runId, 0, It.IsAny<CancellationToken>())).ReturnsAsync(
        [
            new AgentRunEvent(AgentRunEventType.ApprovalRequested, "approval", DateTimeOffset.UtcNow)
            {
                RunId = runId,
                TenantId = Tenant,
                Sequence = 1,
                Data = new { toolCallId = "call-1", toolName = "create_template", arguments = """{"name":"Summer"}""" }
            }
        ]);
        var orchestrator = new Mock<IAgentRunOrchestrator>();
        orchestrator.Setup(o => o.ProcessRunAsync(It.IsAny<AgentRunId>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(AsyncEnumerable.Empty<AgentRunEvent>());
        var controller = new RunsController(
            orchestrator.Object, new InMemoryAgentRegistry([_agent]), Mock.Of<ISystemSettingsStore>(), _runs, Mock.Of<IRunEventBus>(),
            events.Object, new InMemoryChatStore(), Mock.Of<IRunCancellationStore>(), Mock.Of<IAgentFileStore>(), Mock.Of<IAgentRuntime>(),
            NullLogger<RunsController>.Instance, new CliAttachmentPolicy(new CliAgentOptions()));
        var user = new ClaimsPrincipal(new ClaimsIdentity(
        [
            .. TestAccess.Administrator(),
            new Claim(ClaimTypes.NameIdentifier, "u1"),
            new Claim(LariClaimTypes.TenantId, Tenant)
        ], "test"));
        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = user } };
        return controller;
    }

    private CreateRunRequest Request(string toolCallId)
        => new(_agent.Id.Value, null, "call it Spring", null, Adjusts: new AdjustedCall(_declinedRun, toolCallId));

    private async Task<IReadOnlyList<AgentRun>> CreatedAsync()
        => await _runs.ListStaleByStateAsync(AgentRunState.Created, DateTimeOffset.UtcNow.AddDays(1), null, 10, Ct);

    [Fact]
    public async Task TheRunKeepsThePersonsWordsAndTellsTheModelAboutTheDeclinedCall()
    {
        var controller = await ControllerAsync("u1");

        Assert.IsNotType<BadRequestObjectResult>(await controller.Create(Request("call-1")));

        var run = Assert.Single(await CreatedAsync());
        Assert.Equal("call it Spring", run.Input);
        Assert.Equal("call it Spring", run.InputPreview);
        Assert.Contains("create_template", run.ModelContext, StringComparison.Ordinal);
        Assert.Contains("Summer", run.ModelContext, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("u2", "call-1")]
    [InlineData("u1", "call-9")]
    public async Task ACallThatIsNotTheCallersOrDoesNotExistIsRefused(string owner, string toolCallId)
    {
        var controller = await ControllerAsync(owner);

        Assert.IsType<BadRequestObjectResult>(await controller.Create(Request(toolCallId)));

        Assert.Empty(await CreatedAsync());
    }
}
