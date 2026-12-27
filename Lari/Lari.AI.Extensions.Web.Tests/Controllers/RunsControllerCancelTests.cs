using System.Security.Claims;
using Lari.AI.Api.Controllers;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Conversations.Infrastructure.InMemory;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Lari.AI.Runtime.Runs.Orchestration;
using Lari.AI.Runtime.Shared.Concurrency;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Controllers;

/// <summary>
/// A single-node host registers a lock service that grants every lease and its orchestrator takes none, so the cancel route must not
/// take a run that is executing for one without an executor.
/// </summary>
public sealed class RunsControllerCancelTests
{
    private const string Tenant = "t1";

    [Fact]
    public async Task CancellingARunTheSingleNodeOrchestratorExecutesLeavesTheRequestForIt()
    {
        var (orchestrator, runs, cancellations, controller, runId) = await CreateAsync();
        using var executing = orchestrator.TryHoldIdleRun(runId);

        var result = await controller.Cancel(runId.Value);

        Assert.IsType<AcceptedResult>(result);
        Assert.True(await cancellations.IsCancellationRequestedAsync(runId, TestContext.Current.CancellationToken));
        var run = await runs.GetAsync(runId, Tenant, TestContext.Current.CancellationToken);
        Assert.Equal(AgentRunState.Running, run!.State);
    }

    [Fact]
    public async Task CancellingARunNobodyExecutesEndsItAndReleasesTheHold()
    {
        var (orchestrator, runs, cancellations, controller, runId) = await CreateAsync();

        var result = await controller.Cancel(runId.Value);

        Assert.IsType<OkObjectResult>(result);
        Assert.False(await cancellations.IsCancellationRequestedAsync(runId, TestContext.Current.CancellationToken));
        var run = await runs.GetAsync(runId, Tenant, TestContext.Current.CancellationToken);
        Assert.Equal(AgentRunState.Cancelled, run!.State);
        using var hold = orchestrator.TryHoldIdleRun(runId);
        Assert.NotNull(hold);
    }

    private static async Task<(SingleNodeAgentRunOrchestrator, InMemoryRunStore, InMemoryRunCancellationStore, RunsController, AgentRunId)> CreateAsync()
    {
        var runs = new InMemoryRunStore();
        var cancellations = new InMemoryRunCancellationStore();
        var orchestrator = new SingleNodeAgentRunOrchestrator(Mock.Of<IAgentRuntime>(), runs, cancellationStore: cancellations);
        var runId = AgentRunId.Create();
        await runs.CreateAsync(
            new AgentRun(runId, AgentId.Create(), AgentVersionId.Create(), AgentRunState.Running, "hi", Tenant, DateTimeOffset.UtcNow) { UserId = "u1" },
            TestContext.Current.CancellationToken);
        var controller = new RunsController(
            orchestrator, new InMemoryAgentRegistry([]), Mock.Of<ISystemSettingsStore>(), runs, new InMemoryRunEventBus(),
            new InMemoryAgentRunEventStore(), new InMemoryChatStore(), cancellations, null!, Mock.Of<IAgentRuntime>(),
            NullLogger<RunsController>.Instance, locks: new NoOpDistributedLockService())
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(
                        [new Claim(ClaimTypes.NameIdentifier, "u1"), new Claim(LariClaimTypes.TenantId, Tenant)], "test"))
                }
            }
        };
        return (orchestrator, runs, cancellations, controller, runId);
    }
}
