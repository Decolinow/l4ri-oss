using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Core.Runs.Domain;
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
/// <c>ApprovalDecided</c> as a hook trigger. The event is published by the approval route (on any replica); the replica that resumes
/// the run hands the decision to the hooks of that event type, once, with the tool name so a <c>tool == '...'</c> condition works.
/// </summary>
public sealed class ApprovalDecidedHookTests
{
    private sealed class RecordingExecutor : IHookExecutor
    {
        public List<(string Target, AgentRunEvent Event)> Calls { get; } = [];

        public Task ExecuteAsync(HookAction action, AgentExecutionContext context, AgentRunEvent @event, CancellationToken cancellationToken = default)
        {
            lock (Calls)
            {
                Calls.Add((action.Target, @event));
            }

            return Task.CompletedTask;
        }
    }

    private sealed class Invoker : IToolInvoker
    {
        public ValueTask<ToolInvocationResult> InvokeAsync(ToolInvocationContext context, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(new ToolInvocationResult(context.ToolUseId, "ok"));
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> CallSecretTool()
    {
        var update = new ChatResponseUpdate();
        update.Contents.Add(new FunctionCallContent("call-1", "SecretTool"));
        yield return update;
        await Task.Yield();
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> Reply(string text)
    {
        yield return new ChatResponseUpdate { Contents = { new TextContent(text) } };
        await Task.Yield();
    }

    private static (InMemoryAgentRuntime Runtime, AgentDefinition Agent, RecordingExecutor Executor) Create(params AgentHookDefinition[] hooks)
    {
        var agent = AgentDefinitions.CreateDefault("Hooked", "Has hooks.", "System Prompt", hooks: hooks) with
        {
            Tools = new List<ToolDescriptor>
            {
                new ToolDescriptor("SecretTool", "Needs approval", []) { RequiresApproval = true }
            }
        };
        var registry = new InMemoryAgentRegistry();
        registry.Register(agent);
        var scripted = new Queue<IAsyncEnumerable<ChatResponseUpdate>>([CallSecretTool(), Reply("done")]);
        var mock = new Mock<IChatClient>();
        mock.Setup(c => c.GetStreamingResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()))
            .Returns(() => scripted.Dequeue());
        var executor = new RecordingExecutor();
        var chatStore = new InMemoryChatStore();
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: registry,
            chatClientProvider: new DefaultChatClientProvider(mock.Object),
            toolInvoker: new Invoker(),
            runStore: new InMemoryRunStore(),
            runEventBus: new InMemoryRunEventBus(),
            sessionStore: chatStore,
            messageStore: chatStore,
            hookService: new DefaultHookService(executor));
        return (runtime, agent, executor);
    }

    private static async Task<AgentRunId> StartAsync(InMemoryAgentRuntime runtime, AgentDefinition agent)
    {
        var started = await runtime.RunAsync(
                new AgentRunRequest(agent.Id, "go") { TenantId = string.Empty, SessionId = Guid.NewGuid().ToString() },
                cancellationToken: TestContext.Current.CancellationToken)
            .ToListAsync(TestContext.Current.CancellationToken);
        return started[0].RunId;
    }

    [Fact]
    public async Task AHookOnApprovalDecided_RunsOnceWhenTheRunResumes_WithTheDecisionAndTheToolName()
    {
        var (runtime, agent, executor) = Create(
            new AgentHookDefinition("on-decision", AgentRunEventType.ApprovalDecided, new HookAction(HookActionType.ExecuteTool, "audit")),
            new AgentHookDefinition("only-secret-approved", AgentRunEventType.ApprovalDecided,
                new HookAction(HookActionType.ExecuteTool, "notify"), Condition: "tool == 'SecretTool' and message contains 'approved'"),
            new AgentHookDefinition("only-rejected", AgentRunEventType.ApprovalDecided,
                new HookAction(HookActionType.ExecuteTool, "never"), Condition: "message contains 'rejected'"));
        var runId = await StartAsync(runtime, agent);

        // The decision alone runs no hook: the route publishes the event, the resuming replica dispatches the hooks.
        await runtime.ApproveToolAsync(runId, string.Empty, "call-1", decidedBy: "approver-1", cancellationToken: TestContext.Current.CancellationToken);
        Assert.Empty(executor.Calls);

        await runtime.ResumeAsync(runId, string.Empty, cancellationToken: TestContext.Current.CancellationToken)
            .ToListAsync(TestContext.Current.CancellationToken);

        Assert.Equal(["audit", "notify"], executor.Calls.Select(call => call.Target));
        var @event = executor.Calls[0].Event;
        Assert.Equal(AgentRunEventType.ApprovalDecided, @event.Type);
        Assert.Equal(runId, @event.RunId);
        var data = System.Text.Json.JsonSerializer.SerializeToElement(@event.Data);
        Assert.Equal("call-1", data.GetProperty("toolCallId").GetString());
        Assert.Equal("SecretTool", data.GetProperty("toolName").GetString());
        Assert.Equal("approved", data.GetProperty("decision").GetString());
        Assert.Equal("approver-1", data.GetProperty("decidedBy").GetString());
    }

    [Fact]
    public async Task ARejection_RunsTheRejectedHooksWithTheReason()
    {
        var (runtime, agent, executor) = Create(
            new AgentHookDefinition("on-rejection", AgentRunEventType.ApprovalDecided,
                new HookAction(HookActionType.ExecuteTool, "escalate"), Condition: "message contains 'rejected'"),
            new AgentHookDefinition("on-approval", AgentRunEventType.ApprovalDecided,
                new HookAction(HookActionType.ExecuteTool, "never"), Condition: "message contains 'approved'"));
        var runId = await StartAsync(runtime, agent);

        await runtime.RejectToolAsync(runId, string.Empty, "call-1", reason: "too risky", decidedBy: "approver-1", cancellationToken: TestContext.Current.CancellationToken);
        await runtime.ResumeAsync(runId, string.Empty, cancellationToken: TestContext.Current.CancellationToken)
            .ToListAsync(TestContext.Current.CancellationToken);

        var call = Assert.Single(executor.Calls);
        Assert.Equal("escalate", call.Target);
        var data = System.Text.Json.JsonSerializer.SerializeToElement(call.Event.Data);
        Assert.Equal("rejected", data.GetProperty("decision").GetString());
        Assert.Equal("too risky", data.GetProperty("reason").GetString());
    }
}
