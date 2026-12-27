using Microsoft.Extensions.DependencyInjection;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Conversations.Infrastructure.InMemory;
using Lari.AI.Runtime.Providers.Application;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Microsoft.Extensions.AI;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Execution.Domain;

/// <summary>
/// Regression tests for the approval-resume defects found in the 2026-10-23 validation. <see cref="HumanInTheLoopTests"/> covers a single approval round;
/// these cover a second round, a batch that pauses part-way, a resume without a session, and a
/// resume by a runtime instance that did not start the run.
/// </summary>
public sealed class HumanInTheLoopResumeTests
{
    /// <summary>Lets the first <paramref name="open"/> questions through and refuses the rest.</summary>
    private sealed class ClosingBrand(int open) : IRunSpendGate
    {
        private int _asked;

        public ValueTask<string?> RefusalAsync(string tenantId, string brandId, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(++_asked > open ? "brand ceiling reached" : null);
    }

    [Fact]
    public async Task RunAsync_StopsBeforeTheNextModelCall_WhenTheBrandCeilingIsReachedMidRun()
    {
        var token = TestContext.Current.CancellationToken;
        var fixture = ResumeFixture.Create(withSession: true, Turn(("SafeTool", "call-1")), Text("never sent"));
        var runtime = fixture.CreateRuntimeWith(new RecordingRunEventBus(), new InMemoryAgentRunEventStore(), runSpendGate: new ClosingBrand(1));

        var events = new List<AgentRunEvent>();
        await Record.ExceptionAsync(async () =>
        {
            await foreach (var evt in runtime.RunAsync(fixture.Request() with { TenantId = "t1", BrandId = "b1" }, cancellationToken: token))
            {
                events.Add(evt);
            }
        });

        Assert.Contains(events, e => e.Type == AgentRunEventType.BudgetExceeded);
        Assert.Single(fixture.RequestsSeenByModel);
    }

    [Fact]
    public async Task ResumeAsync_DoesNotCallTheModel_WhenTheBrandCeilingWasReachedWhileWaiting()
    {
        var token = TestContext.Current.CancellationToken;
        var fixture = ResumeFixture.Create(withSession: true, Turn(("SecretTool", "call-1")), Text("never sent"));
        var runtime = fixture.CreateRuntimeWith(new RecordingRunEventBus(), new InMemoryAgentRunEventStore(), runSpendGate: new ClosingBrand(1));
        var started = await runtime.RunAsync(fixture.Request() with { TenantId = "t1", BrandId = "b1" }, cancellationToken: token)
            .ToListAsync(token);
        var runId = started[0].RunId;
        await runtime.ApproveToolAsync(runId, "t1", "call-1", decidedBy: "approver-1", cancellationToken: token);

        var resumed = await runtime.ResumeAsync(runId, "t1", cancellationToken: token).ToListAsync(token);

        Assert.Contains(resumed, e => e.Type == AgentRunEventType.BudgetExceeded);
        Assert.Single(fixture.RequestsSeenByModel);
        Assert.Equal(AgentRunState.Failed, (await fixture.RunStore.GetAsync(runId, "t1", token))!.State);
    }

    [Fact]
    public async Task ResumeAsync_WhenSecondApprovalIsRequested_LeavesRunWaitingForApproval()
    {
        // resume used to mark the run Completed after the loop stopped on a new approval.
        var fixture = ResumeFixture.Create(
            withSession: true,
            Turn(("SecretTool", "call-1")),
            Turn(("SecretTool", "call-2")),
            Text("done"));

        var started = await fixture.Runtime.RunAsync(fixture.Request(), cancellationToken: TestContext.Current.CancellationToken)
            .ToListAsync(TestContext.Current.CancellationToken);
        var runId = started[0].RunId;

        await fixture.Runtime.ApproveToolAsync(runId, string.Empty, "call-1", decidedBy: "approver-1", cancellationToken: TestContext.Current.CancellationToken);
        var resumed = await fixture.Runtime.ResumeAsync(runId, string.Empty, cancellationToken: TestContext.Current.CancellationToken)
            .ToListAsync(TestContext.Current.CancellationToken);

        Assert.Contains(resumed, e => e.Type == AgentRunEventType.ApprovalRequested && e.Message.Contains("call-2", StringComparison.Ordinal));
        Assert.Equal(AgentRunState.WaitingForApproval, (await fixture.RunStore.GetAsync(runId, string.Empty, TestContext.Current.CancellationToken))!.State);

        await fixture.Runtime.ApproveToolAsync(runId, string.Empty, "call-2", decidedBy: "approver-1", cancellationToken: TestContext.Current.CancellationToken);
        await fixture.Runtime.ResumeAsync(runId, string.Empty, cancellationToken: TestContext.Current.CancellationToken)
            .ToListAsync(TestContext.Current.CancellationToken);

        Assert.Equal(AgentRunState.Completed, (await fixture.RunStore.GetAsync(runId, string.Empty, TestContext.Current.CancellationToken))!.State);
        Assert.Equal(new[] { "call-1", "call-2" }, fixture.Invoker.Invoked);
    }

    [Fact]
    public async Task ResumeAsync_CompletesWithTheFinalResponseOfTheResumedRun()
    {
        var fixture = ResumeFixture.Create(
            withSession: true,
            Turn(("SecretTool", "call-1")),
            Text("All done after approval."));

        var started = await fixture.Runtime.RunAsync(fixture.Request(), cancellationToken: TestContext.Current.CancellationToken)
            .ToListAsync(TestContext.Current.CancellationToken);
        var runId = started[0].RunId;
        // The run waits: it has not completed, so no event carries a response yet.
        Assert.DoesNotContain(started, e => e.Type == AgentRunEventType.RunCompleted);

        await fixture.Runtime.ApproveToolAsync(runId, string.Empty, "call-1", decidedBy: "approver-1", cancellationToken: TestContext.Current.CancellationToken);
        var resumed = await fixture.Runtime.ResumeAsync(runId, string.Empty, cancellationToken: TestContext.Current.CancellationToken)
            .ToListAsync(TestContext.Current.CancellationToken);

        var completed = Assert.Single(resumed, e => e.Type == AgentRunEventType.RunCompleted);
        var data = System.Text.Json.JsonSerializer.SerializeToElement(completed.Data);
        Assert.Equal("All done after approval.", data.GetProperty("output").GetString());
        Assert.False(data.GetProperty("outputTruncated").GetBoolean());
    }

    [Fact]
    public async Task ResumeAfterTheBusForgotTheRun_ContinuesAboveTheStoredSequence()
    {
        // A run that waits for a decision publishes nothing, and the bus forgets a quiet run (the Redis stream expires): a resume that
        // seeded its counter from the bus alone would renumber from 1 over the stored history.
        var fixture = ResumeFixture.Create(
            withSession: true,
            Turn(("SecretTool", "call-1")),
            Text("done"));
        var started = await fixture.Runtime.RunAsync(fixture.Request(), cancellationToken: TestContext.Current.CancellationToken)
            .ToListAsync(TestContext.Current.CancellationToken);
        var runId = started[0].RunId;
        Assert.True(fixture.EventBus.Published.Max(e => e.Sequence) < 40);
        var store = new InMemoryAgentRunEventStore();
        await store.AppendAsync(
            new AgentRunEvent(AgentRunEventType.ApprovalRequested, "stored", DateTimeOffset.UtcNow) { RunId = runId, Sequence = 40 },
            TestContext.Current.CancellationToken);
        var runtime = fixture.CreateRuntimeWith(new ForgetfulBus(), store);

        await runtime.ApproveToolAsync(runId, string.Empty, "call-1", decidedBy: "approver-1", cancellationToken: TestContext.Current.CancellationToken);
        var resumed = await runtime.ResumeAsync(runId, string.Empty, cancellationToken: TestContext.Current.CancellationToken)
            .ToListAsync(TestContext.Current.CancellationToken);

        Assert.Equal(41, resumed.First(e => e.Type == AgentRunEventType.AgentStarted).Sequence);
        Assert.Equal(resumed.Select(e => e.Sequence).OrderBy(n => n), resumed.Select(e => e.Sequence));
        Assert.All(resumed, e => Assert.True(e.Sequence > 40));
    }

    [Fact]
    public async Task ToolCallStarted_IsPublishedOnlyOnceAfterApproval()
    {
        // a call that is waiting for approval has not started. ToolCallStarted must be
        // published after the approval gate, once, and not again on resume.
        var fixture = ResumeFixture.Create(
            withSession: true,
            Turn(("SecretTool", "call-1")),
            Text("done"));

        var started = await fixture.Runtime.RunAsync(fixture.Request(), cancellationToken: TestContext.Current.CancellationToken)
            .ToListAsync(TestContext.Current.CancellationToken);
        var runId = started[0].RunId;

        Assert.DoesNotContain(started, e => e.Type == AgentRunEventType.ToolCallStarted);
        Assert.Contains(started, e => e.Type == AgentRunEventType.ApprovalRequested);

        await fixture.Runtime.ApproveToolAsync(runId, string.Empty, "call-1", decidedBy: "approver-1", cancellationToken: TestContext.Current.CancellationToken);
        var resumed = await fixture.Runtime.ResumeAsync(runId, string.Empty, cancellationToken: TestContext.Current.CancellationToken)
            .ToListAsync(TestContext.Current.CancellationToken);

        Assert.Single(resumed, e => e.Type == AgentRunEventType.ToolCallStarted);
    }

    [Fact]
    public async Task ApproveToolAsync_ForCallThatIsNotThePausedCall_IsRefused()
    {
        // an approval must name the call that paused the run. A call that already ran in the
        // batch, or a call the model has not requested, must not be pre-approved.
        var fixture = ResumeFixture.Create(
            withSession: true,
            Turn(("SafeTool", "safe-1"), ("SecretTool", "secret-1")),
            Text("done"));

        var started = await fixture.Runtime.RunAsync(fixture.Request(), cancellationToken: TestContext.Current.CancellationToken)
            .ToListAsync(TestContext.Current.CancellationToken);
        var runId = started[0].RunId;

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => fixture.Runtime.ApproveToolAsync(runId, string.Empty, "safe-1", decidedBy: "approver-1", cancellationToken: TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => fixture.Runtime.ApproveToolAsync(runId, string.Empty, "not-requested", decidedBy: "approver-1", cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(AgentRunState.WaitingForApproval, (await fixture.RunStore.GetAsync(runId, string.Empty, TestContext.Current.CancellationToken))!.State);
    }

    [Fact]
    public async Task ApproveToolAsync_RecordsWhoDecided_OnTheToolCallStartedEvent()
    {
        // the approver is recorded with the call's event, so the run shows who authorised it.
        var fixture = ResumeFixture.Create(
            withSession: true,
            Turn(("SecretTool", "call-1")),
            Text("done"));

        var started = await fixture.Runtime.RunAsync(fixture.Request(), cancellationToken: TestContext.Current.CancellationToken)
            .ToListAsync(TestContext.Current.CancellationToken);
        var runId = started[0].RunId;

        await fixture.Runtime.ApproveToolAsync(runId, string.Empty, "call-1", decidedBy: "approver-7", cancellationToken: TestContext.Current.CancellationToken);
        var resumed = await fixture.Runtime.ResumeAsync(runId, string.Empty, cancellationToken: TestContext.Current.CancellationToken)
            .ToListAsync(TestContext.Current.CancellationToken);

        var toolStarted = Assert.Single(resumed, e => e.Type == AgentRunEventType.ToolCallStarted);
        Assert.Contains("approver-7", System.Text.Json.JsonSerializer.Serialize(toolStarted.Data), StringComparison.Ordinal);
    }

    [Fact]
    public async Task CancelWaitingRunAsync_EndsWaitingRunAsCancelledAndDropsTheDecision()
    {
        // a run waiting for an approval can be ended by its owner. It ends as Cancelled with a
        // RunCancelled event, its checkpoint is dropped, and the paused call can no longer be decided or resumed.
        var fixture = ResumeFixture.Create(
            withSession: true,
            Turn(("SecretTool", "call-1")),
            Text("done"));

        var started = await fixture.Runtime.RunAsync(fixture.Request(), cancellationToken: TestContext.Current.CancellationToken)
            .ToListAsync(TestContext.Current.CancellationToken);
        var runId = started[0].RunId;

        await fixture.Runtime.CancelWaitingRunAsync(runId, string.Empty, TestContext.Current.CancellationToken);

        var run = (await fixture.RunStore.GetAsync(runId, string.Empty, TestContext.Current.CancellationToken))!;
        Assert.Equal(AgentRunState.Cancelled, run.State);
        Assert.Null(run.ToolCallCheckpoint);
        Assert.Empty(fixture.Invoker.Invoked);
        Assert.Contains(fixture.EventBus.Published, e => e.Type == AgentRunEventType.RunCancelled && e.RunId == runId);
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => fixture.Runtime.ResumeAsync(runId, string.Empty, cancellationToken: TestContext.Current.CancellationToken)
                .ToListAsync(TestContext.Current.CancellationToken).AsTask());
        Assert.Empty(fixture.Invoker.Invoked);
    }

    [Fact]
    public async Task CancelWaitingRunAsync_WritesAResultForEveryCallOfThePausedRound()
    {
        // A run that ends inside a tool round must not leave an unanswered call in the session.
        var fixture = ResumeFixture.Create(
            withSession: true,
            Turn(("SafeTool", "safe-1"), ("SecretTool", "secret-1")),
            Text("done"));

        var started = await fixture.Runtime.RunAsync(fixture.Request(), cancellationToken: TestContext.Current.CancellationToken)
            .ToListAsync(TestContext.Current.CancellationToken);
        var runId = started[0].RunId;
        var run = (await fixture.RunStore.GetAsync(runId, string.Empty, TestContext.Current.CancellationToken))!;

        await fixture.Runtime.CancelWaitingRunAsync(runId, string.Empty, TestContext.Current.CancellationToken);

        var history = await fixture.ChatStore.GetHistoryAsync(Guid.Parse(run.SessionId!), string.Empty, 50, TestContext.Current.CancellationToken);
        var last = history[^1];
        Assert.Equal(ChatRole.Tool, last.Role);
        var results = last.AIContents.OfType<FunctionResultContent>().ToList();
        Assert.Equal(2, results.Count);
        Assert.Equal("safe-1", results[0].CallId);
        Assert.NotEqual(ToolPairSanitizer.InterruptedResult, results[0].Result?.ToString());
        Assert.Equal("secret-1", results[1].CallId);
        Assert.Equal(ToolPairSanitizer.InterruptedResult, results[1].Result?.ToString());
    }

    [Fact]
    public async Task CancelWaitingRunAsync_ForRunThatIsNotWaiting_IsRefused()
    {
        var fixture = ResumeFixture.Create(
            withSession: true,
            Text("done"));

        var started = await fixture.Runtime.RunAsync(fixture.Request(), cancellationToken: TestContext.Current.CancellationToken)
            .ToListAsync(TestContext.Current.CancellationToken);
        var runId = started[0].RunId;

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => fixture.Runtime.CancelWaitingRunAsync(runId, string.Empty, TestContext.Current.CancellationToken));
        Assert.Equal(AgentRunState.Completed, (await fixture.RunStore.GetAsync(runId, string.Empty, TestContext.Current.CancellationToken))!.State);
    }

    [Fact]
    public async Task ResumeAsync_KeepsToolCallLimitAcrossApprovalRounds()
    {
        // MaxToolCalls counts the whole run. Two calls ran before the approval round, so a
        // limit of two must stop the run before the third call runs, even after the resume.
        var fixture = ResumeFixture.CreateWithLimits(
            withSession: true,
            new RuntimeLimits(MaxToolCalls: 2),
            Turn(("SafeTool", "safe-1")),
            Turn(("SecretTool", "secret-1")),
            Turn(("SafeTool", "safe-2")),
            Text("done"));

        var started = await fixture.Runtime.RunAsync(fixture.Request(), cancellationToken: TestContext.Current.CancellationToken)
            .ToListAsync(TestContext.Current.CancellationToken);
        var runId = started[0].RunId;

        await fixture.Runtime.ApproveToolAsync(runId, string.Empty, "secret-1", decidedBy: "approver-1", cancellationToken: TestContext.Current.CancellationToken);
        await fixture.Runtime.ResumeAsync(runId, string.Empty, cancellationToken: TestContext.Current.CancellationToken)
            .ToListAsync(TestContext.Current.CancellationToken);

        Assert.Equal(new[] { "safe-1", "secret-1" }, fixture.Invoker.Invoked);
        Assert.Equal(AgentRunState.Capped, (await fixture.RunStore.GetAsync(runId, string.Empty, TestContext.Current.CancellationToken))!.State);
    }

    [Fact]
    public async Task ResumeAsync_WhenTheAgentIsGone_EndsTheRunAsFailedWithTheReason()
    {
        var fixture = ResumeFixture.Create(
            withSession: true,
            Turn(("SecretTool", "call-1")),
            Text("done"));

        var started = await fixture.Runtime.RunAsync(fixture.Request(), cancellationToken: TestContext.Current.CancellationToken)
            .ToListAsync(TestContext.Current.CancellationToken);
        var runId = started[0].RunId;
        await fixture.Runtime.ApproveToolAsync(runId, string.Empty, "call-1", decidedBy: "approver-1", cancellationToken: TestContext.Current.CancellationToken);
        await fixture.RemoveAgentAsync();

        var resumed = await fixture.Runtime.ResumeAsync(runId, string.Empty, cancellationToken: TestContext.Current.CancellationToken)
            .ToListAsync(TestContext.Current.CancellationToken);

        var failed = Assert.Single(resumed, e => e.Type == AgentRunEventType.RunFailed);
        Assert.Contains("no longer exists", failed.Message);
        Assert.Equal(AgentRunState.Failed, (await fixture.RunStore.GetAsync(runId, string.Empty, TestContext.Current.CancellationToken))!.State);
    }

    [Fact]
    public async Task ExpiredToolApproval_IsRefusedAndTheSweepEndsTheRun()
    {
        var fixture = ResumeFixture.Create(
            withSession: true,
            Turn(("SecretTool", "call-1")),
            Text("done"));
        var started = await fixture.Runtime.RunAsync(fixture.Request(), cancellationToken: TestContext.Current.CancellationToken)
            .ToListAsync(TestContext.Current.CancellationToken);
        var runId = started[0].RunId;
        var ct = TestContext.Current.CancellationToken;
        var run = (await fixture.RunStore.GetAsync(runId, string.Empty, ct))!;
        await fixture.RunStore.SetToolCallCheckpointAsync(
            runId, run.ToolCallCheckpoint! with { CreatedAt = DateTimeOffset.UtcNow.AddDays(-8) }, ct);
        var options = new ToolApprovalOptions();
        var runtime = fixture.CreateRuntimeWith(new RecordingRunEventBus(), new InMemoryAgentRunEventStore(), options);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => runtime.ApproveToolAsync(runId, string.Empty, "call-1", decidedBy: "approver-1", cancellationToken: ct));

        var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection()
            .AddSingleton<Lari.AI.Core.Agents.Ports.IAgentRuntime>(runtime)
            .BuildServiceProvider();
        var sweeper = new Lari.AI.Runtime.Runs.Application.ToolApprovalExpiryService(
            fixture.RunStore, services, options,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<Lari.AI.Runtime.Runs.Application.ToolApprovalExpiryService>.Instance);

        Assert.Equal(1, await sweeper.SweepAsync(ct));
        Assert.Equal(AgentRunState.Cancelled, (await fixture.RunStore.GetAsync(runId, string.Empty, ct))!.State);
        Assert.Equal(0, await sweeper.SweepAsync(ct));
    }

    [Fact]
    public async Task ExpiredToolApprovalOfASuspendedTenant_WaitsUntilTheTenantIsActiveAgain()
    {
        var fixture = ResumeFixture.Create(
            withSession: true,
            Turn(("SecretTool", "call-1")),
            Text("done"));
        var ct = TestContext.Current.CancellationToken;
        var started = await fixture.Runtime.RunAsync(fixture.Request(), cancellationToken: ct).ToListAsync(ct);
        var runId = started[0].RunId;
        var run = (await fixture.RunStore.GetAsync(runId, string.Empty, ct))!;
        await fixture.RunStore.SetToolCallCheckpointAsync(
            runId, run.ToolCallCheckpoint! with { CreatedAt = DateTimeOffset.UtcNow.AddDays(-8) }, ct);
        var status = Lari.AI.Core.Identity.Domain.TenantStatus.Suspended;
        var tenants = new Moq.Mock<Lari.AI.Core.Identity.Ports.ITenantStore>();
        tenants.Setup(store => store.GetAsync(string.Empty, Moq.It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new Lari.AI.Core.Identity.Domain.Tenant(
                "t", "t", status, false, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));
        var options = new ToolApprovalOptions();
        var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection()
            .AddSingleton<Lari.AI.Core.Agents.Ports.IAgentRuntime>(
                fixture.CreateRuntimeWith(new RecordingRunEventBus(), new InMemoryAgentRunEventStore(), options))
            .AddSingleton(tenants.Object)
            .BuildServiceProvider();
        var sweeper = new Lari.AI.Runtime.Runs.Application.ToolApprovalExpiryService(
            fixture.RunStore, services, options,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<Lari.AI.Runtime.Runs.Application.ToolApprovalExpiryService>.Instance);

        Assert.Equal(0, await sweeper.SweepAsync(ct));
        Assert.Equal(AgentRunState.WaitingForApproval, (await fixture.RunStore.GetAsync(runId, string.Empty, ct))!.State);

        status = Lari.AI.Core.Identity.Domain.TenantStatus.Active;
        Assert.Equal(1, await sweeper.SweepAsync(ct));
    }

    [Fact]
    public async Task FreshToolApproval_IsNotTouchedByTheSweep()
    {
        var fixture = ResumeFixture.Create(
            withSession: true,
            Turn(("SecretTool", "call-1")),
            Text("done"));
        var ct = TestContext.Current.CancellationToken;
        var started = await fixture.Runtime.RunAsync(fixture.Request(), cancellationToken: ct).ToListAsync(ct);
        var runId = started[0].RunId;
        var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection()
            .AddSingleton<Lari.AI.Core.Agents.Ports.IAgentRuntime>(fixture.Runtime)
            .BuildServiceProvider();
        var sweeper = new Lari.AI.Runtime.Runs.Application.ToolApprovalExpiryService(
            fixture.RunStore, services, new ToolApprovalOptions(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<Lari.AI.Runtime.Runs.Application.ToolApprovalExpiryService>.Instance);

        Assert.Equal(0, await sweeper.SweepAsync(ct));
        Assert.Equal(AgentRunState.WaitingForApproval, (await fixture.RunStore.GetAsync(runId, string.Empty, ct))!.State);
    }

    [Theory]
    [InlineData(AgentRunState.Cancelled, true)]
    [InlineData(AgentRunState.Failed, true)]
    [InlineData(AgentRunState.TimedOut, true)]
    [InlineData(AgentRunState.Completed, false)]
    public void CanTransition_FromWaitingForApproval_OnlyToTerminalFailureStatesAndRunning(AgentRunState target, bool allowed)
    {
        // a waiting run must be able to end as cancelled, failed or timed out. Completion
        // goes through Running, because the resumed loop is the one that completes the run.
        Assert.Equal(allowed, Lari.AI.Runtime.Runs.Orchestration.AgentRunStateMachine.CanTransition(AgentRunState.WaitingForApproval, target));
    }

    [Fact]
    public async Task RunAsync_ToolCallWithParameterOfWrongType_FailsValidationBeforeApproval()
    {
        // a supplied parameter must match its declared type. The call is rejected before the
        // approval gate, so no human approval is spent on a call that would fail.
        var registry = new InMemoryAgentRegistry();
        var agent = AgentDefinitions.CreateDefault("TypedAgent", "Desc", "System Prompt") with
        {
            Tools = new List<ToolDescriptor>
            {
                new ToolDescriptor("SecretTool", "Needs approval", [new ToolParameterDescriptor("count", "Count", "int", true)])
                {
                    RequiresApproval = true
                }
            }
        };
        registry.Register(agent);

        var scripted = new Queue<IAsyncEnumerable<ChatResponseUpdate>>(new[]
        {
            ArgumentsTurn("SecretTool", "call-1", new Dictionary<string, object?> { ["count"] = "seven" }),
            Text("understood")
        });
        var mock = new Mock<IChatClient>();
        mock.Setup(c => c.GetStreamingResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()))
            .Returns(() => scripted.Dequeue());

        var runtime = new InMemoryAgentRuntime(
            agentRegistry: registry,
            chatClientProvider: new DefaultChatClientProvider(mock.Object),
            runStore: new InMemoryRunStore());

        var events = await runtime.RunAsync(new AgentRunRequest(agent.Id, "go") { TenantId = string.Empty }, cancellationToken: TestContext.Current.CancellationToken)
            .ToListAsync(TestContext.Current.CancellationToken);

        Assert.DoesNotContain(events, e => e.Type == AgentRunEventType.ApprovalRequested);
        Assert.Contains(events, e => e.Type == AgentRunEventType.ToolCallCompleted && e.Message.Contains("count", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RunAsync_WhenDelegatedChildWaitsForApproval_ParentReportsItAndChildCanBeResumed()
    {
        // a child that pauses for approval has not completed, so the parent pauses on it too. The parent
        // resumes with the child's result once the child completes, and the waiting call is approvable on the child.
        var child = AgentDefinitions.CreateDefault("Child Specialist", "Child agent") with
        {
            Tools = new List<ToolDescriptor> { new ToolDescriptor("SecretTool", "Needs approval", []) { RequiresApproval = true } }
        };
        var parent = AgentDefinitions.CreateDefault("Orchestrator", "Parent agent", delegationTargets: [child.Id]);

        var registry = new InMemoryAgentRegistry([parent, child]);
        var runStore = new InMemoryRunStore();
        var invoker = new CountingInvoker();
        var scripted = new Queue<IAsyncEnumerable<ChatResponseUpdate>>(new[]
        {
            ArgumentsTurn("delegate_to_child_specialist", "delegate-1", new Dictionary<string, object?> { ["task"] = "Do it." }),
            Turn(("SecretTool", "child-call-1")),
            Text("child done"),
            Text("parent done")
        });
        var mock = new Mock<IChatClient>();
        mock.Setup(c => c.GetStreamingResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()))
            .Returns(() => scripted.Dequeue());

        var runtime = new InMemoryAgentRuntime(
            agentRegistry: registry,
            chatClientProvider: new DefaultChatClientProvider(mock.Object),
            toolInvoker: invoker,
            runStore: runStore);

        var events = await runtime.RunAsync(new AgentRunRequest(parent.Id, "go") { TenantId = string.Empty }, cancellationToken: TestContext.Current.CancellationToken)
            .ToListAsync(TestContext.Current.CancellationToken);
        var parentRunId = events[0].RunId;

        var delegationCompleted = Assert.Single(events, e => e.Type == AgentRunEventType.DelegationCompleted);
        var reported = System.Text.Json.JsonDocument.Parse(System.Text.Json.JsonSerializer.Serialize(delegationCompleted.Data)).RootElement;
        Assert.Equal("WaitingForApproval", reported.GetProperty("status").GetString());
        Assert.Equal("child-call-1", reported.GetProperty("pendingToolCallId").GetString());
        var childRunId = new AgentRunId(reported.GetProperty("childRunId").GetGuid());

        Assert.Equal(AgentRunState.WaitingForApproval, (await runStore.GetAsync(childRunId, string.Empty, TestContext.Current.CancellationToken))!.State);
        Assert.Equal(AgentRunState.WaitingForApproval, (await runStore.GetAsync(parentRunId, string.Empty, TestContext.Current.CancellationToken))!.State);
        Assert.Equal(childRunId, (await runStore.GetAsync(parentRunId, string.Empty, TestContext.Current.CancellationToken))!
            .ToolCallCheckpoint!.WaitingForDelegation!.ChildRunId);
        Assert.Empty(invoker.Invoked);

        // Approving the child resumes it, and its completion resumes the parent with the child's result.
        await runtime.ApproveToolAsync(childRunId, string.Empty, "child-call-1", decidedBy: "approver-1", cancellationToken: TestContext.Current.CancellationToken);
        var resumedEvents = await runtime.ResumeAsync(childRunId, string.Empty, cancellationToken: TestContext.Current.CancellationToken)
            .ToListAsync(TestContext.Current.CancellationToken);

        Assert.Equal(new[] { "child-call-1" }, invoker.Invoked);
        Assert.Equal(AgentRunState.Completed, (await runStore.GetAsync(childRunId, string.Empty, TestContext.Current.CancellationToken))!.State);
        Assert.Equal(AgentRunState.Completed, (await runStore.GetAsync(parentRunId, string.Empty, TestContext.Current.CancellationToken))!.State);
        Assert.Contains(resumedEvents, e => e.RunId == parentRunId && e.Type == AgentRunEventType.RunCompleted);
    }

    private static IAsyncEnumerable<ChatResponseUpdate> ArgumentsTurn(string name, string callId, Dictionary<string, object?> arguments)
        => ArgumentsTurnAsync(name, callId, arguments);

    private static async IAsyncEnumerable<ChatResponseUpdate> ArgumentsTurnAsync(string name, string callId, Dictionary<string, object?> arguments)
    {
        yield return new ChatResponseUpdate { Contents = { new FunctionCallContent(callId, name, arguments) } };
        await Task.Yield();
    }

    [Fact]
    public async Task ResumeAsync_WithoutDecision_KeepsRunWaitingForApproval()
    {
        // a resume with no decision re-requests approval; the run must stay paused.
        var fixture = ResumeFixture.Create(
            withSession: true,
            Turn(("SecretTool", "call-1")),
            Text("done"));

        var started = await fixture.Runtime.RunAsync(fixture.Request(), cancellationToken: TestContext.Current.CancellationToken)
            .ToListAsync(TestContext.Current.CancellationToken);
        var runId = started[0].RunId;

        var resumed = await fixture.Runtime.ResumeAsync(runId, string.Empty, cancellationToken: TestContext.Current.CancellationToken)
            .ToListAsync(TestContext.Current.CancellationToken);

        Assert.Contains(resumed, e => e.Type == AgentRunEventType.ApprovalRequested);
        Assert.Equal(AgentRunState.WaitingForApproval, (await fixture.RunStore.GetAsync(runId, string.Empty, TestContext.Current.CancellationToken))!.State);
        Assert.Empty(fixture.Invoker.Invoked);
    }

    [Fact]
    public async Task ResumeAsync_AfterMixedBatchPause_ExecutesEachCallOnceAndReportsEveryResult()
    {
        // a batch [SafeTool, SecretTool] paused on SecretTool. SafeTool already ran and
        // must not run again on resume; the model must still see both results.
        var fixture = ResumeFixture.Create(
            withSession: true,
            Turn(("SafeTool", "safe-1"), ("SecretTool", "secret-1")),
            Text("done"));

        var started = await fixture.Runtime.RunAsync(fixture.Request(), cancellationToken: TestContext.Current.CancellationToken)
            .ToListAsync(TestContext.Current.CancellationToken);
        var runId = started[0].RunId;
        await fixture.Runtime.ApproveToolAsync(runId, string.Empty, "secret-1", decidedBy: "approver-1", cancellationToken: TestContext.Current.CancellationToken);
        await fixture.Runtime.ResumeAsync(runId, string.Empty, cancellationToken: TestContext.Current.CancellationToken)
            .ToListAsync(TestContext.Current.CancellationToken);

        Assert.Equal(new[] { "safe-1", "secret-1" }, fixture.Invoker.Invoked);
        Assert.Equal(AgentRunState.Completed, (await fixture.RunStore.GetAsync(runId, string.Empty, TestContext.Current.CancellationToken))!.State);
        Assert.Equal(new[] { "safe-1", "secret-1" }, fixture.ResultCallIdsSeenByModelOnResume());
    }

    [Fact]
    public async Task ResumeAsync_WithoutSessionOrMessageStore_ExecutesApprovedCall()
    {
        // with no durable history the approved call used to be dropped and the run
        // completed silently.
        var fixture = ResumeFixture.Create(
            withSession: false,
            Turn(("SecretTool", "call-x")),
            Text("done"));

        var started = await fixture.Runtime.RunAsync(fixture.Request(), cancellationToken: TestContext.Current.CancellationToken)
            .ToListAsync(TestContext.Current.CancellationToken);
        var runId = started[0].RunId;
        await fixture.Runtime.ApproveToolAsync(runId, string.Empty, "call-x", decidedBy: "approver-1", cancellationToken: TestContext.Current.CancellationToken);

        var resumed = await fixture.Runtime.ResumeAsync(runId, string.Empty, cancellationToken: TestContext.Current.CancellationToken)
            .ToListAsync(TestContext.Current.CancellationToken);

        Assert.Equal(new[] { "call-x" }, fixture.Invoker.Invoked);
        Assert.Contains(resumed, e => e.Type == AgentRunEventType.OutputDeltaProduced && e.Message == "done");
        Assert.Equal(AgentRunState.Completed, (await fixture.RunStore.GetAsync(runId, string.Empty, TestContext.Current.CancellationToken))!.State);
    }

    [Fact]
    public async Task ResumeAsync_WithoutSessionAfterMixedBatchPause_ExecutesEachCallOnce()
    {
        // a session-less mixed batch must resume without re-running
        // the completed call and without dropping the approved one.
        var fixture = ResumeFixture.Create(
            withSession: false,
            Turn(("SafeTool", "safe-1"), ("SecretTool", "secret-1")),
            Text("done"));

        var started = await fixture.Runtime.RunAsync(fixture.Request(), cancellationToken: TestContext.Current.CancellationToken)
            .ToListAsync(TestContext.Current.CancellationToken);
        var runId = started[0].RunId;
        await fixture.Runtime.ApproveToolAsync(runId, string.Empty, "secret-1", decidedBy: "approver-1", cancellationToken: TestContext.Current.CancellationToken);
        await fixture.Runtime.ResumeAsync(runId, string.Empty, cancellationToken: TestContext.Current.CancellationToken)
            .ToListAsync(TestContext.Current.CancellationToken);

        Assert.Equal(new[] { "safe-1", "secret-1" }, fixture.Invoker.Invoked);
        Assert.Equal(AgentRunState.Completed, (await fixture.RunStore.GetAsync(runId, string.Empty, TestContext.Current.CancellationToken))!.State);
    }

    [Fact]
    public async Task ResumeAsync_AfterRestartWithSession_ExecutesEachCallOnce()
    {
        // the saved transcript is gone, so the resume must rebuild the
        // batch from chat history, which must already hold the results of the calls that ran.
        var fixture = ResumeFixture.Create(
            withSession: true,
            Turn(("SafeTool", "safe-1"), ("SecretTool", "secret-1")),
            Text("done"));

        var started = await fixture.Runtime.RunAsync(fixture.Request(), cancellationToken: TestContext.Current.CancellationToken)
            .ToListAsync(TestContext.Current.CancellationToken);
        var runId = started[0].RunId;

        var restarted = fixture.CreateRestartedRuntime();
        await restarted.ApproveToolAsync(runId, string.Empty, "secret-1", decidedBy: "approver-1", cancellationToken: TestContext.Current.CancellationToken);
        await restarted.ResumeAsync(runId, string.Empty, cancellationToken: TestContext.Current.CancellationToken)
            .ToListAsync(TestContext.Current.CancellationToken);

        Assert.Equal(new[] { "safe-1", "secret-1" }, fixture.Invoker.Invoked);
        Assert.Equal(AgentRunState.Completed, (await fixture.RunStore.GetAsync(runId, string.Empty, TestContext.Current.CancellationToken))!.State);
    }

    [Fact]
    public async Task ResumeAsync_AfterRestartWithoutSession_ResumesFromTheStoredTranscriptAndClearsIt()
    {
        // A run without a session keeps its transcript in the checkpoint, so a new instance over the same
        // stores approves and resumes it; the stored transcript is gone once the run has been resumed.
        var fixture = ResumeFixture.Create(
            withSession: false,
            Turn(("SafeTool", "safe-1"), ("SecretTool", "call-x")),
            Text("done"));

        var started = await fixture.Runtime.RunAsync(fixture.Request(), cancellationToken: TestContext.Current.CancellationToken)
            .ToListAsync(TestContext.Current.CancellationToken);
        var runId = started[0].RunId;
        var paused = (await fixture.RunStore.GetAsync(runId, string.Empty, TestContext.Current.CancellationToken))!;
        Assert.False(string.IsNullOrEmpty(paused.ToolCallCheckpoint?.TranscriptJson));

        var restarted = fixture.CreateRestartedRuntime();
        await restarted.ApproveToolAsync(runId, string.Empty, "call-x", decidedBy: "approver-1", cancellationToken: TestContext.Current.CancellationToken);
        var resumed = await restarted.ResumeAsync(runId, string.Empty, cancellationToken: TestContext.Current.CancellationToken)
            .ToListAsync(TestContext.Current.CancellationToken);

        Assert.Contains(resumed, e => e.Type == AgentRunEventType.OutputDeltaProduced && e.Message == "done");
        Assert.Equal(new[] { "safe-1", "call-x" }, fixture.Invoker.Invoked);
        var finished = (await fixture.RunStore.GetAsync(runId, string.Empty, TestContext.Current.CancellationToken))!;
        Assert.Equal(AgentRunState.Completed, finished.State);
        Assert.Null(finished.ToolCallCheckpoint);
        // The model saw the original conversation on the continuation request: system prompt, input, the round and its results.
        var continuation = fixture.RequestsSeenByModel[1];
        Assert.Contains(continuation, message => message.Role == ChatRole.User && message.Text == "go");
        Assert.Contains(continuation.SelectMany(message => message.Contents).OfType<FunctionResultContent>(), result => result.CallId == "safe-1");
    }

    [Fact]
    public async Task ResumeAsync_ForACheckpointWithoutATranscript_FailsExplicitlyAndKeepsRunWaiting()
    {
        // A run paused by an earlier build has no stored transcript and no session: it cannot be recovered.
        // The resume must fail with an explicit error instead of completing silently, and the run stays waiting.
        var fixture = ResumeFixture.Create(
            withSession: false,
            Turn(("SecretTool", "call-x")),
            Text("done"));

        var started = await fixture.Runtime.RunAsync(fixture.Request(), cancellationToken: TestContext.Current.CancellationToken)
            .ToListAsync(TestContext.Current.CancellationToken);
        var runId = started[0].RunId;
        var paused = (await fixture.RunStore.GetAsync(runId, string.Empty, TestContext.Current.CancellationToken))!;
        await fixture.RunStore.SetToolCallCheckpointAsync(
            runId, paused.ToolCallCheckpoint! with { TranscriptJson = null }, TestContext.Current.CancellationToken);

        var restarted = fixture.CreateRestartedRuntime();

        // The paused call cannot be continued without a transcript, so the decision is refused.
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => restarted.ApproveToolAsync(runId, string.Empty, "call-x", decidedBy: "approver-1", cancellationToken: TestContext.Current.CancellationToken));

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => restarted.ResumeAsync(runId, string.Empty, cancellationToken: TestContext.Current.CancellationToken)
                .ToListAsync(TestContext.Current.CancellationToken).AsTask());

        Assert.Empty(fixture.Invoker.Invoked);
        Assert.Equal(AgentRunState.WaitingForApproval, (await fixture.RunStore.GetAsync(runId, string.Empty, TestContext.Current.CancellationToken))!.State);
    }

    [Fact]
    public async Task Pause_WhenTheTranscriptExceedsTheLimit_FailsTheRunWithOneTerminalEventAndStoresNothing()
    {
        var fixture = ResumeFixture.CreateWithLimits(
            withSession: false,
            RuntimeLimits.Default with { MaxPausedTranscriptBytes = 64 },
            Turn(("SecretTool", "call-1")),
            Text("done"));

        var events = await fixture.Runtime.RunAsync(fixture.Request(), cancellationToken: TestContext.Current.CancellationToken)
            .ToListAsync(TestContext.Current.CancellationToken);
        var runId = events[0].RunId;

        var failed = Assert.Single(events, e => e.Type == AgentRunEventType.RunFailed);
        Assert.Equal("The run's transcript is too large to pause.", failed.Message);
        Assert.DoesNotContain(events, e => e.Type == AgentRunEventType.ApprovalRequested);
        var run = (await fixture.RunStore.GetAsync(runId, string.Empty, TestContext.Current.CancellationToken))!;
        Assert.Equal(AgentRunState.Failed, run.State);
        Assert.Null(run.ToolCallCheckpoint);
        Assert.Empty(fixture.Invoker.Invoked);
    }

    [Fact]
    public async Task Pause_WithTheDefaultLimit_AdmitsAMultiRoundTranscript()
    {
        var fixture = ResumeFixture.Create(
            withSession: false,
            Turn(("SafeTool", "safe-1")),
            Turn(("SafeTool", "safe-2")),
            Turn(("SecretTool", "secret-1")),
            Text("done"));

        var events = await fixture.Runtime.RunAsync(fixture.Request(), cancellationToken: TestContext.Current.CancellationToken)
            .ToListAsync(TestContext.Current.CancellationToken);

        Assert.Contains(events, e => e.Type == AgentRunEventType.ApprovalRequested);
        var run = (await fixture.RunStore.GetAsync(events[0].RunId, string.Empty, TestContext.Current.CancellationToken))!;
        Assert.Equal(AgentRunState.WaitingForApproval, run.State);
        Assert.False(string.IsNullOrEmpty(run.ToolCallCheckpoint?.TranscriptJson));
    }

    [Fact]
    public async Task ResumeAsync_AfterRestart_KeepsReasoningProtectedDataAndToolCallsByteForByte()
    {
        const string signature = "EqQBCkYIAxgCIkD+/signature/with+symbols==\u00e9";
        var fixture = ResumeFixture.Create(
            withSession: false,
            ReasoningThenCall(signature, "SecretTool", "call-r"),
            Text("done"));

        var started = await fixture.Runtime.RunAsync(fixture.Request(), cancellationToken: TestContext.Current.CancellationToken)
            .ToListAsync(TestContext.Current.CancellationToken);
        var runId = started[0].RunId;

        var restarted = fixture.CreateRestartedRuntime();
        await restarted.ApproveToolAsync(runId, string.Empty, "call-r", decidedBy: "approver-1", cancellationToken: TestContext.Current.CancellationToken);
        await restarted.ResumeAsync(runId, string.Empty, cancellationToken: TestContext.Current.CancellationToken)
            .ToListAsync(TestContext.Current.CancellationToken);

        var continuation = fixture.RequestsSeenByModel[1];
        var reasoning = Assert.Single(continuation.SelectMany(message => message.Contents).OfType<TextReasoningContent>());
        Assert.Equal(signature, reasoning.ProtectedData);
        Assert.Contains(continuation.SelectMany(message => message.Contents).OfType<FunctionCallContent>(), call => call.CallId == "call-r" && call.Name == "SecretTool");
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> ReasoningThenCall(string protectedData, string name, string callId)
    {
        yield return new ChatResponseUpdate { Contents = { new TextReasoningContent("thinking") { ProtectedData = protectedData } } };
        yield return new ChatResponseUpdate { Contents = { new FunctionCallContent(callId, name) } };
        await Task.Yield();
    }

    private static IAsyncEnumerable<ChatResponseUpdate> Turn(params (string Name, string CallId)[] calls)
        => CallsAsync(calls);

    private static async IAsyncEnumerable<ChatResponseUpdate> CallsAsync((string Name, string CallId)[] calls)
    {
        var update = new ChatResponseUpdate();
        foreach (var (name, callId) in calls)
        {
            update.Contents.Add(new FunctionCallContent(callId, name));
        }

        yield return update;
        await Task.Yield();
    }

    private static IAsyncEnumerable<ChatResponseUpdate> Text(string text)
        => TextAsync(text);

    private static async IAsyncEnumerable<ChatResponseUpdate> TextAsync(string text)
    {
        yield return new ChatResponseUpdate { Contents = { new TextContent(text) } };
        await Task.Yield();
    }

    private sealed class CountingInvoker : IToolInvoker
    {
        public List<string> Invoked { get; } = [];

        public ValueTask<ToolInvocationResult> InvokeAsync(ToolInvocationContext context, CancellationToken cancellationToken = default)
        {
            Invoked.Add(context.ToolUseId);
            return ValueTask.FromResult(new ToolInvocationResult(context.ToolUseId, "ok"));
        }
    }

    private sealed class ResumeFixture
    {
        private readonly InMemoryAgentRegistry _registry;
        private readonly IChatClientProvider _chatClientProvider;
        private readonly InMemoryChatStore _chatStore;
        private readonly List<List<ChatMessage>> _requests;
        private readonly RuntimeLimits? _limits;

        private ResumeFixture(
            AgentDefinition agent,
            InMemoryAgentRegistry registry,
            IChatClientProvider chatClientProvider,
            InMemoryRunStore runStore,
            InMemoryChatStore chatStore,
            CountingInvoker invoker,
            List<List<ChatMessage>> requests,
            RuntimeLimits? limits,
            bool withSession)
        {
            Agent = agent;
            _registry = registry;
            _chatClientProvider = chatClientProvider;
            _chatStore = chatStore;
            _requests = requests;
            _limits = limits;
            RunStore = runStore;
            Invoker = invoker;
            WithSession = withSession;
            Runtime = CreateRuntime(true);
        }

        public AgentDefinition Agent { get; }

        public InMemoryChatStore ChatStore => _chatStore;

        public InMemoryRunStore RunStore { get; }

        public CountingInvoker Invoker { get; }

        public RecordingRunEventBus EventBus { get; } = new();

        public InMemoryAgentRuntime Runtime { get; }

        private bool WithSession { get; }

        public static ResumeFixture Create(bool withSession, params IAsyncEnumerable<ChatResponseUpdate>[] turns)
            => CreateWithLimits(withSession, limits: null, turns);

        public static ResumeFixture CreateWithLimits(
            bool withSession,
            RuntimeLimits? limits,
            params IAsyncEnumerable<ChatResponseUpdate>[] turns)
        {
            var registry = new InMemoryAgentRegistry();
            var agent = AgentDefinitions.CreateDefault("ResumeAgent", "Desc", "System Prompt") with
            {
                Tools = new List<ToolDescriptor>
                {
                    new ToolDescriptor("SafeTool", "Safe", []),
                    new ToolDescriptor("SecretTool", "Needs approval", []) { RequiresApproval = true }
                }
            };
            registry.Register(agent);

            var scripted = new Queue<IAsyncEnumerable<ChatResponseUpdate>>(turns);
            var requests = new List<List<ChatMessage>>();
            var mock = new Mock<IChatClient>();
            mock.Setup(c => c.GetStreamingResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()))
                .Returns((IEnumerable<ChatMessage> messages, ChatOptions? options, CancellationToken cancellationToken) =>
                {
                    requests.Add(messages.ToList());
                    return scripted.Dequeue();
                });

            return new ResumeFixture(
                agent,
                registry,
                new DefaultChatClientProvider(mock.Object),
                new InMemoryRunStore(),
                new InMemoryChatStore(),
                new CountingInvoker(),
                requests,
                limits,
                withSession);
        }

        public async Task RemoveAgentAsync()
            => await _registry.DeleteAsync(Agent.Id, string.Empty, TestContext.Current.CancellationToken);

        public AgentRunRequest Request()
            => new(Agent.Id, "go")
            { TenantId = string.Empty, 
                SessionId = WithSession ? Guid.NewGuid().ToString() : null
            };

        /// <summary>
        /// A runtime that shares the registry, stores, tools and model with the original one but
        /// is a new instance, as after a process restart.
        /// </summary>
        public InMemoryAgentRuntime CreateRestartedRuntime()
            => CreateRuntime(withPendingToolBatchStore: false);

        /// <summary>A new runtime instance over the same registry, stores, tools and model, with its own bus and event history.</summary>
        public InMemoryAgentRuntime CreateRuntimeWith(IRunEventBus bus, IAgentRunEventStore store, ToolApprovalOptions? toolApprovals = null,
            IRunSpendGate? runSpendGate = null)
            => new(
                agentRegistry: _registry,
                chatClientProvider: _chatClientProvider,
                toolInvoker: Invoker,
                runStore: RunStore,
                runEventBus: bus,
                sessionStore: _chatStore,
                messageStore: _chatStore,
                runtimeLimits: _limits,
                runEventStore: store,
                toolApprovalOptions: toolApprovals,
                runSpendGate: runSpendGate);

        /// <summary>The messages of each model request, in order.</summary>
        public IReadOnlyList<List<ChatMessage>> RequestsSeenByModel => _requests;

        /// <summary>Call ids of the tool results the model received on its request after the resume.</summary>
        public List<string> ResultCallIdsSeenByModelOnResume()
            => _requests[1]
                .SelectMany(message => message.Contents)
                .OfType<FunctionResultContent>()
                .Select(result => result.CallId)
                .ToList();

        private InMemoryAgentRuntime CreateRuntime(bool withPendingToolBatchStore)
        {
            return WithSession
                ? new InMemoryAgentRuntime(
                    agentRegistry: _registry,
                    chatClientProvider: _chatClientProvider,
                    toolInvoker: Invoker,
                    runStore: RunStore,
                    runEventBus: EventBus,
                    sessionStore: _chatStore,
                    messageStore: _chatStore,
                    runtimeLimits: _limits)
                : new InMemoryAgentRuntime(
                    agentRegistry: _registry,
                    chatClientProvider: _chatClientProvider,
                    toolInvoker: Invoker,
                    runStore: RunStore,
                    runEventBus: EventBus,
                    runtimeLimits: _limits);
        }
    }

    /// <summary>A bus that has forgotten every run: it accepts events and reports no last sequence.</summary>
    private sealed class ForgetfulBus : IRunEventBus
    {
        private readonly InMemoryRunEventBus _inner = new();

        public ValueTask PublishAsync(AgentRunEvent runEvent, CancellationToken cancellationToken = default)
            => _inner.PublishAsync(runEvent, cancellationToken);

        public IAsyncEnumerable<AgentRunEvent> SubscribeAsync(
            AgentRunId runId,
            long? afterSequence = null,
            CancellationToken cancellationToken = default)
            => _inner.SubscribeAsync(runId, afterSequence, cancellationToken);

        public ValueTask<long> GetLastSequenceAsync(AgentRunId runId, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(0L);
    }

    /// <summary>An in-memory run event bus that also keeps every published event for assertions.</summary>
    private sealed class RecordingRunEventBus : IRunEventBus
    {
        private readonly InMemoryRunEventBus _inner = new();

        public List<AgentRunEvent> Published { get; } = [];

        public async ValueTask PublishAsync(AgentRunEvent runEvent, CancellationToken cancellationToken = default)
        {
            Published.Add(runEvent);
            await _inner.PublishAsync(runEvent, cancellationToken);
        }

        public IAsyncEnumerable<AgentRunEvent> SubscribeAsync(
            AgentRunId runId,
            long? afterSequence = null,
            CancellationToken cancellationToken = default)
            => _inner.SubscribeAsync(runId, afterSequence, cancellationToken);

        public ValueTask<long> GetLastSequenceAsync(AgentRunId runId, CancellationToken cancellationToken = default)
            => _inner.GetLastSequenceAsync(runId, cancellationToken);
    }
}
