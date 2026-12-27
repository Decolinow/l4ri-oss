using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Identity.Authorization;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Conversations.Infrastructure.InMemory;
using Lari.AI.Runtime.Providers.Application;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Microsoft.Extensions.AI;
using Moq;
using System.Text.Json;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Execution.Domain;

public class HumanInTheLoopTests
{
    [Fact]
    public async Task RunAsync_WithApprovalRequired_PausesAndResumes()
    {
        // Arrange
        var registry = new InMemoryAgentRegistry();
        var runStore = new InMemoryRunStore();
        var chatStore = new InMemoryChatStore();

        var agent = AgentDefinitions.CreateDefault("ApproverAgent", "Desc", "System Prompt") with
        {
            Tools = new List<ToolDescriptor> { new ToolDescriptor("SecretTool", "Does magic", []) { RequiresApproval = true } }
        };
        registry.Register(agent);

        var mockChatClient = new Mock<IChatClient>();

        // First call: returns a tool call
        mockChatClient
            .SetupSequence(c => c.GetStreamingResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()))
            .Returns(ToAsyncEnumerableWithTool("SecretTool", "call-123"))
            .Returns(ToAsyncEnumerable("Tool executed successfully."));

        var runtime = new InMemoryAgentRuntime(
            agentRegistry: registry,
            chatClientProvider: new DefaultChatClientProvider(mockChatClient.Object),
            runStore: runStore,
            sessionStore: chatStore,
            messageStore: chatStore
        );

        var sessionId = Guid.NewGuid().ToString();
        var request = new AgentRunRequest(agent.Id, "Use the secret tool.") { TenantId = string.Empty, SessionId = sessionId };

        // Act - Step 1: Run until pause
        var results1 = await runtime.RunAsync(request, cancellationToken: TestContext.Current.CancellationToken).ToListAsync(cancellationToken: TestContext.Current.CancellationToken);

        // Assert Step 1
        Assert.Contains(results1, e => e.Type == AgentRunEventType.ApprovalRequested);
        var runRecord = await runStore.GetAsync(results1[0].RunId, string.Empty, cancellationToken: TestContext.Current.CancellationToken);
        Assert.NotNull(runRecord);
        Assert.Equal(AgentRunState.WaitingForApproval, runRecord.State);

        // Act - Step 2: Approve and Resume
        await runtime.ApproveToolAsync(results1[0].RunId, string.Empty, "call-123", decidedBy: "approver-1", cancellationToken: TestContext.Current.CancellationToken);
        var results2 = await runtime.ResumeAsync(results1[0].RunId, string.Empty, cancellationToken: TestContext.Current.CancellationToken).ToListAsync(cancellationToken: TestContext.Current.CancellationToken);

        // Assert Step 2
        Assert.Contains(results2, e => e.Type == AgentRunEventType.ToolCallStarted);
        Assert.Contains(results2, e => e.Type == AgentRunEventType.OutputDeltaProduced && e.Message == "Tool executed successfully.");

        var runRecordFinal = await runStore.GetAsync(results1[0].RunId, string.Empty, cancellationToken: TestContext.Current.CancellationToken);
        Assert.NotNull(runRecordFinal);
        Assert.Equal(AgentRunState.Completed, runRecordFinal.State);
    }

    [Fact]
    public async Task ApproveToolAsync_WhenTheRequesterCanNoLongerRunTheTool_RefusesAndRecordsNothing()
    {
        var registry = new InMemoryAgentRegistry();
        var runStore = new InMemoryRunStore();
        var chatStore = new InMemoryChatStore();
        var agent = AgentDefinitions.CreateDefault("ApproverAgent", "Desc", "System Prompt") with
        {
            Tools = new List<ToolDescriptor>
            {
                new ToolDescriptor("SecretTool", "Does magic", []) { RequiresApproval = true, RequiredPermissions = ["lari.tools.execute"] }
            }
        };
        registry.Register(agent);
        var mockChatClient = new Mock<IChatClient>();
        mockChatClient
            .Setup(c => c.GetStreamingResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()))
            .Returns(ToAsyncEnumerableWithTool("SecretTool", "call-123"));
        var allowed = true;
        var authorization = new Mock<Lari.AI.Core.Identity.Ports.ILariAuthorizationService>();
        authorization
            .Setup(a => a.IsAuthorizedAsync(It.IsAny<string>(), It.IsAny<AgentDefinition>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        authorization
            .Setup(a => a.AuthorizeToolAsync(It.IsAny<ToolDescriptor>(), It.IsAny<ToolInvocationContext>(), It.IsAny<CancellationToken>()))
            .Returns(() => ValueTask.FromResult(allowed ? ToolAuthorizationDecision.Allowed() : ToolAuthorizationDecision.Denied("removed")));
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: registry,
            chatClientProvider: new DefaultChatClientProvider(mockChatClient.Object),
            runStore: runStore,
            sessionStore: chatStore,
            messageStore: chatStore,
            authorizationService: authorization.Object);
        var request = new AgentRunRequest(agent.Id, "Use the secret tool.") { TenantId = string.Empty, UserId = "asker", SessionId = Guid.NewGuid().ToString() };
        var events = await runtime.RunAsync(request, cancellationToken: TestContext.Current.CancellationToken).ToListAsync(cancellationToken: TestContext.Current.CancellationToken);
        allowed = false;

        await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.ApproveToolAsync(events[0].RunId, string.Empty, "call-123", decidedBy: "approver-1", cancellationToken: TestContext.Current.CancellationToken));

        var run = await runStore.GetAsync(events[0].RunId, string.Empty, TestContext.Current.CancellationToken);
        Assert.Equal(AgentRunState.WaitingForApproval, run!.State);
        Assert.Null(run.ToolCallCheckpoint!.ApprovalGranted);
    }

    [Fact]
    public async Task ApproveToolAsync_WhenTheRequesterIsDeactivated_SaysSoAndRecordsNothing()
    {
        var registry = new InMemoryAgentRegistry();
        var runStore = new InMemoryRunStore();
        var chatStore = new InMemoryChatStore();
        var users = new Lari.AI.Runtime.Identity.Infrastructure.InMemory.InMemoryUserAccessStore();
        var now = DateTimeOffset.UtcNow;
        var profile = new Lari.AI.Core.Identity.Domain.UserAccessProfile("asker", string.Empty, "asker@example.test", "Asker", [], [], false, now, now);
        await users.UpsertAsync(new Lari.AI.Core.Identity.Domain.UserAccessAccount(profile, "hash", "salt", 1), TestContext.Current.CancellationToken);
        var agent = AgentDefinitions.CreateDefault("ApproverAgent", "Desc", "System Prompt") with
        {
            Tools = new List<ToolDescriptor> { new ToolDescriptor("SecretTool", "Does magic", []) { RequiresApproval = true } }
        };
        registry.Register(agent);
        var mockChatClient = new Mock<IChatClient>();
        mockChatClient
            .Setup(c => c.GetStreamingResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()))
            .Returns(ToAsyncEnumerableWithTool("SecretTool", "call-123"));
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: registry,
            chatClientProvider: new DefaultChatClientProvider(mockChatClient.Object),
            runStore: runStore,
            sessionStore: chatStore,
            messageStore: chatStore,
            userAccess: users);
        var request = new AgentRunRequest(agent.Id, "Use the secret tool.") { TenantId = string.Empty, UserId = "asker", SessionId = Guid.NewGuid().ToString() };
        var events = await runtime.RunAsync(request, cancellationToken: TestContext.Current.CancellationToken).ToListAsync(cancellationToken: TestContext.Current.CancellationToken);

        var refusal = await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.ApproveToolAsync(events[0].RunId, string.Empty, "call-123", decidedBy: "approver-1", cancellationToken: TestContext.Current.CancellationToken));

        Assert.Contains("is deactivated", refusal.Message);
        var run = await runStore.GetAsync(events[0].RunId, string.Empty, TestContext.Current.CancellationToken);
        Assert.Null(run!.ToolCallCheckpoint!.ApprovalGranted);
    }

    [Fact]
    public async Task ApprovalRequested_CarriesTheArgumentsThatWillBeInvoked()
    {
        var registry = new InMemoryAgentRegistry();
        var runStore = new InMemoryRunStore();
        var chatStore = new InMemoryChatStore();
        var agent = AgentDefinitions.CreateDefault("ApproverAgent", "Desc", "System Prompt") with
        {
            Tools = new List<ToolDescriptor>
            {
                new ToolDescriptor("SecretTool", "Does magic", []) { RequiresApproval = true, Risk = ToolRisk.Write }
            }
        };
        registry.Register(agent);

        var call = new FunctionCallContent(
            "call-123",
            "SecretTool",
            new Dictionary<string, object?> { ["target"] = "card-1", ["count"] = 2 });
        var mockChatClient = new Mock<IChatClient>();
        mockChatClient
            .SetupSequence(c => c.GetStreamingResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()))
            .Returns(ToAsyncEnumerableWithCall(call))
            .Returns(ToAsyncEnumerable("Done."));
        var invoker = new RecordingToolInvoker();
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: registry,
            chatClientProvider: new DefaultChatClientProvider(mockChatClient.Object),
            runStore: runStore,
            sessionStore: chatStore,
            messageStore: chatStore,
            toolInvoker: invoker);

        var request = new AgentRunRequest(agent.Id, "Use the secret tool.")
        {
            TenantId = string.Empty,
            SessionId = Guid.NewGuid().ToString()
        };
        var paused = await runtime.RunAsync(request, cancellationToken: TestContext.Current.CancellationToken)
            .ToListAsync(cancellationToken: TestContext.Current.CancellationToken);

        var approval = Assert.Single(paused, e => e.Type == AgentRunEventType.ApprovalRequested);
        using var data = JsonDocument.Parse(JsonSerializer.Serialize(approval.Data));
        Assert.Equal("Write", data.RootElement.GetProperty("risk").GetString());
        Assert.True(data.RootElement.GetProperty("requiresApproval").GetBoolean());

        var runId = paused[0].RunId;
        await runtime.ApproveToolAsync(runId, string.Empty, "call-123", decidedBy: "approver-1", cancellationToken: TestContext.Current.CancellationToken);
        await runtime.ResumeAsync(runId, string.Empty, cancellationToken: TestContext.Current.CancellationToken)
            .ToListAsync(cancellationToken: TestContext.Current.CancellationToken);

        var invoked = Assert.Single(invoker.Arguments);
        Assert.Equal(invoked, data.RootElement.GetProperty("arguments").GetRawText());
    }

    private sealed class RecordingToolInvoker : IToolInvoker
    {
        public List<string> Arguments { get; } = [];

        public ValueTask<ToolInvocationResult> InvokeAsync(
            ToolInvocationContext context, CancellationToken cancellationToken = default)
        {
            Arguments.Add(context.Arguments);
            return ValueTask.FromResult(new ToolInvocationResult(context.ToolUseId, "ok") { ToolName = context.ToolName });
        }
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> ToAsyncEnumerableWithCall(FunctionCallContent call)
    {
        yield return new ChatResponseUpdate { Contents = { call } };
        await Task.Yield();
    }

    [Fact]
    public async Task RunAsync_WithDestructiveRiskTool_RequiresApprovalEvenWithoutExplicitFlag()
    {
        // A tool author who forgets to set RequiresApproval=true on a
        // Destructive-risk tool must still get a human-approval gate
        // (spec §25 default-approval requirement for destructive operations).
        var registry = new InMemoryAgentRegistry();
        var runStore = new InMemoryRunStore();
        var chatStore = new InMemoryChatStore();

        var agent = AgentDefinitions.CreateDefault("DestroyerAgent", "Desc", "System Prompt") with
        {
            Tools = new List<ToolDescriptor>
            {
                new ToolDescriptor("DestructiveTool", "Deletes things", [])
                {
                    Risk = ToolRisk.Destructive,
                    RequiresApproval = false
                }
            }
        };
        registry.Register(agent);

        var mockChatClient = new Mock<IChatClient>();
        mockChatClient
            .Setup(c => c.GetStreamingResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()))
            .Returns(ToAsyncEnumerableWithTool("DestructiveTool", "call-456"));

        var runtime = new InMemoryAgentRuntime(
            agentRegistry: registry,
            chatClientProvider: new DefaultChatClientProvider(mockChatClient.Object),
            runStore: runStore,
            sessionStore: chatStore,
            messageStore: chatStore
        );

        var request = new AgentRunRequest(agent.Id, "Destroy the thing.") { TenantId = string.Empty };

        var results = await runtime.RunAsync(request, cancellationToken: TestContext.Current.CancellationToken).ToListAsync(cancellationToken: TestContext.Current.CancellationToken);

        Assert.Contains(results, e => e.Type == AgentRunEventType.ApprovalRequested);
        var runRecord = await runStore.GetAsync(results[0].RunId, string.Empty, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(AgentRunState.WaitingForApproval, runRecord!.State);
    }

    [Fact]
    public async Task ApproveToolAsync_DoesNotLeakApprovalAcrossRunsWithCollidingCallId()
    {
        // Two independent runs whose provider-issued tool-call ids happen to
        // collide (plausible with short/sequential ids). Approving the call
        // in run A must not silently approve the same-id call in run B.
        var registry = new InMemoryAgentRegistry();
        var runStore = new InMemoryRunStore();
        var chatStore = new InMemoryChatStore();

        var agent = AgentDefinitions.CreateDefault("ApproverAgent", "Desc", "System Prompt") with
        {
            Tools = new List<ToolDescriptor> { new ToolDescriptor("SecretTool", "Does magic", []) { RequiresApproval = true } }
        };
        registry.Register(agent);

        const string collidingCallId = "call-shared-id";
        var mockChatClient = new Mock<IChatClient>();
        mockChatClient
            .Setup(c => c.GetStreamingResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()))
            .Returns(ToAsyncEnumerableWithTool("SecretTool", collidingCallId));

        var runtime = new InMemoryAgentRuntime(
            agentRegistry: registry,
            chatClientProvider: new DefaultChatClientProvider(mockChatClient.Object),
            runStore: runStore,
            sessionStore: chatStore,
            messageStore: chatStore
        );

        var runAResults = await runtime.RunAsync(
            new AgentRunRequest(agent.Id, "Run A") { TenantId = string.Empty }, cancellationToken: TestContext.Current.CancellationToken).ToListAsync(cancellationToken: TestContext.Current.CancellationToken);
        var runARunId = runAResults[0].RunId;

        // Approve only run A's call.
        await runtime.ApproveToolAsync(runARunId, string.Empty, collidingCallId, decidedBy: "approver-1", cancellationToken: TestContext.Current.CancellationToken);

        // Run B starts fresh and hits the same tool-call id.
        var runBResults = await runtime.RunAsync(
            new AgentRunRequest(agent.Id, "Run B") { TenantId = string.Empty }, cancellationToken: TestContext.Current.CancellationToken).ToListAsync(cancellationToken: TestContext.Current.CancellationToken);
        var runBRunId = runBResults[0].RunId;

        Assert.Contains(runBResults, e => e.Type == AgentRunEventType.ApprovalRequested);
        var runBRecord = await runStore.GetAsync(runBRunId, string.Empty, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(AgentRunState.WaitingForApproval, runBRecord!.State);
    }

    [Fact]
    public async Task RejectToolAsync_SurfacesReasonToModel_WithoutReRequestingApproval()
    {
        // Regression test: RejectToolAsync used to only flip an internal
        // approve/reject flag that ResumeAsync's approval check treated
        // identically to "no decision yet" — so an explicit rejection made
        // the run re-emit ApprovalRequested and go back to
        // WaitingForApproval forever instead of ever reaching the model.
        // The reviewer's reason must reach the model as the tool's result,
        // and the run must proceed past the rejected call.
        var registry = new InMemoryAgentRegistry();
        var runStore = new InMemoryRunStore();
        var chatStore = new InMemoryChatStore();

        var agent = AgentDefinitions.CreateDefault("ApproverAgent", "Desc", "System Prompt") with
        {
            Tools = new List<ToolDescriptor> { new ToolDescriptor("SecretTool", "Does magic", []) { RequiresApproval = true } }
        };
        registry.Register(agent);

        var callCount = 0;
        List<ChatMessage>? messagesOnResume = null;
        var mockChatClient = new Mock<IChatClient>();
        mockChatClient
            .Setup(c => c.GetStreamingResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()))
            .Returns((IEnumerable<ChatMessage> messages, ChatOptions? options, CancellationToken ct) =>
            {
                callCount++;
                if (callCount == 1)
                {
                    return ToAsyncEnumerableWithTool("SecretTool", "call-rejected");
                }

                messagesOnResume = messages.ToList();
                return ToAsyncEnumerable("Understood, skipping that step.");
            });

        var runtime = new InMemoryAgentRuntime(
            agentRegistry: registry,
            chatClientProvider: new DefaultChatClientProvider(mockChatClient.Object),
            runStore: runStore,
            sessionStore: chatStore,
            messageStore: chatStore
        );

        var sessionId = Guid.NewGuid().ToString();
        var request = new AgentRunRequest(agent.Id, "Use the secret tool.") { TenantId = string.Empty, SessionId = sessionId };

        var results1 = await runtime.RunAsync(request, cancellationToken: TestContext.Current.CancellationToken).ToListAsync(cancellationToken: TestContext.Current.CancellationToken);
        var runId = results1[0].RunId;

        await runtime.RejectToolAsync(runId, string.Empty, "call-rejected", "Not allowed right now.", decidedBy: "approver-1", cancellationToken: TestContext.Current.CancellationToken);
        var results2 = await runtime.ResumeAsync(runId, string.Empty, cancellationToken: TestContext.Current.CancellationToken).ToListAsync(cancellationToken: TestContext.Current.CancellationToken);

        Assert.DoesNotContain(results2, e => e.Type == AgentRunEventType.ApprovalRequested);
        Assert.Contains(
            results2,
            e => e.Type == AgentRunEventType.ToolCallCompleted
                && e.Message.Contains("Not allowed right now.", StringComparison.Ordinal));
        Assert.Contains(
            results2,
            e => e.Type == AgentRunEventType.OutputDeltaProduced && e.Message == "Understood, skipping that step.");

        var runRecordFinal = await runStore.GetAsync(runId, string.Empty, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(AgentRunState.Completed, runRecordFinal!.State);

        Assert.NotNull(messagesOnResume);
        var functionResult = messagesOnResume!
            .SelectMany(m => m.Contents)
            .OfType<FunctionResultContent>()
            .FirstOrDefault(f => f.CallId == "call-rejected");
        Assert.NotNull(functionResult);
        Assert.Contains("Not allowed right now.", functionResult!.Result?.ToString() ?? string.Empty, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_ToolCallMissingARequiredParameter_FailsValidationWithoutRequestingApproval()
    {
        // A call that is missing a required parameter will fail regardless
        // of who approves it, so it must be rejected before spending a
        // human-approval round-trip (spec §16.3: validate schema before
        // authorization/approval).
        var registry = new InMemoryAgentRegistry();
        var runStore = new InMemoryRunStore();
        var chatStore = new InMemoryChatStore();

        var agent = AgentDefinitions.CreateDefault("ValidatorAgent", "Desc", "System Prompt") with
        {
            Tools = new List<ToolDescriptor>
            {
                new ToolDescriptor(
                    "SecretTool",
                    "Does magic",
                    [new ToolParameterDescriptor("requiredArg", "Required", "string", true)])
                {
                    RequiresApproval = true
                }
            }
        };
        registry.Register(agent);

        var mockChatClient = new Mock<IChatClient>();
        mockChatClient
            .Setup(c => c.GetStreamingResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()))
            .Returns(ToAsyncEnumerableWithToolAndArguments("SecretTool", "call-missing-arg", "{}"));

        var runtime = new InMemoryAgentRuntime(
            agentRegistry: registry,
            chatClientProvider: new DefaultChatClientProvider(mockChatClient.Object),
            runStore: runStore,
            sessionStore: chatStore,
            messageStore: chatStore
        );

        var results = await runtime.RunAsync(
            new AgentRunRequest(agent.Id, "Use the secret tool.") { TenantId = string.Empty }, cancellationToken: TestContext.Current.CancellationToken).ToListAsync(cancellationToken: TestContext.Current.CancellationToken);

        Assert.DoesNotContain(results, e => e.Type == AgentRunEventType.ApprovalRequested);
        Assert.Contains(
            results,
            e => e.Type == AgentRunEventType.ToolCallCompleted
                && e.Message.Contains("requiredArg", StringComparison.Ordinal));
        var runRecord = await runStore.GetAsync(results[0].RunId, string.Empty, cancellationToken: TestContext.Current.CancellationToken);
        Assert.NotEqual(AgentRunState.WaitingForApproval, runRecord!.State);
    }

    [Fact]
    public async Task ResumeAsync_WithMultipleToolCalls_DoesNotRepeatCallsCompletedBeforeApproval()
    {
        var registry = new InMemoryAgentRegistry();
        var runStore = new InMemoryRunStore();
        var chatStore = new InMemoryChatStore();
        var agent = AgentDefinitions.CreateDefault("RoundAgent", "Desc", "System Prompt") with
        {
            Tools =
            [
                new ToolDescriptor("SafeTool", "Read-only work", []),
                new ToolDescriptor("GatedTool", "Requires approval", []) { RequiresApproval = true }
            ]
        };
        registry.Register(agent);

        var invocations = new List<string>();
        var invoker = new Mock<IToolInvoker>();
        invoker
            .Setup(tool => tool.InvokeAsync(
                It.IsAny<ToolInvocationContext>(),
                It.IsAny<CancellationToken>()))
            .Returns((ToolInvocationContext context, CancellationToken _) =>
            {
                invocations.Add(context.ToolName);
                return ValueTask.FromResult(new ToolInvocationResult(
                    context.ToolUseId,
                    $"{context.ToolName} result"));
            });

        var modelCallCount = 0;
        var mockChatClient = new Mock<IChatClient>();
        mockChatClient
            .Setup(client => client.GetStreamingResponseAsync(
                It.IsAny<IEnumerable<ChatMessage>>(),
                It.IsAny<ChatOptions>(),
                It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                modelCallCount++;
                return modelCallCount == 1
                    ? ToAsyncEnumerableWithTools(
                        ("SafeTool", "safe-call"),
                        ("GatedTool", "gated-call"))
                    : ToAsyncEnumerable("All approved work is complete.");
            });

        var runtime = new InMemoryAgentRuntime(
            agentRegistry: registry,
            chatClientProvider: new DefaultChatClientProvider(mockChatClient.Object),
            toolInvoker: invoker.Object,
            runStore: runStore,
            sessionStore: chatStore,
            messageStore: chatStore);

        var runEvents = await runtime.RunAsync(
            new AgentRunRequest(agent.Id, "Run both tools") { TenantId = string.Empty, SessionId = Guid.NewGuid().ToString() },
            cancellationToken: TestContext.Current.CancellationToken)
            .ToListAsync(cancellationToken: TestContext.Current.CancellationToken);
        var runId = runEvents[0].RunId;

        var checkpointed = await runStore.GetAsync(
            runId,
            string.Empty,
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(AgentRunState.WaitingForApproval, checkpointed!.State);
        Assert.Contains(
            checkpointed.ToolCallCheckpoint!.CompletedCalls,
            result => result.CallId == "safe-call");

        await runtime.ApproveToolAsync(
            runId,
            string.Empty, "gated-call",
            decidedBy: "approver-1",
            cancellationToken: TestContext.Current.CancellationToken);
        var resumed = await runtime.ResumeAsync(
            runId,
            string.Empty, cancellationToken: TestContext.Current.CancellationToken)
            .ToListAsync(cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(["SafeTool", "GatedTool"], invocations);
        Assert.DoesNotContain(
            resumed,
            evt => evt.Type == AgentRunEventType.ToolCallStarted
                && evt.Message.Contains("SafeTool", StringComparison.Ordinal));
        Assert.Contains(
            resumed,
            evt => evt.Type == AgentRunEventType.OutputDeltaProduced
                && evt.Message == "All approved work is complete.");
        Assert.Equal(
            AgentRunState.Completed,
            (await runStore.GetAsync(runId, string.Empty, TestContext.Current.CancellationToken))!.State);
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> ToAsyncEnumerableWithToolAndArguments(
        string toolName,
        string callId,
        string argumentsJson)
    {
        yield return new ChatResponseUpdate
        {
            Contents = { new FunctionCallContent(callId, toolName, JsonSerializer.Deserialize<Dictionary<string, object?>>(argumentsJson)) }
        };
        await Task.Yield();
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> ToAsyncEnumerable(string text)
    {
        yield return new ChatResponseUpdate { Contents = { new TextContent(text) } };
        await Task.Yield();
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> ToAsyncEnumerableWithTool(string toolName, string callId)
    {
        yield return new ChatResponseUpdate { Contents = { new FunctionCallContent(callId, toolName) } };
        await Task.Yield();
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> ToAsyncEnumerableWithTools(
        params (string ToolName, string CallId)[] tools)
    {
        foreach (var (toolName, callId) in tools)
        {
            yield return new ChatResponseUpdate
            {
                Contents = { new FunctionCallContent(callId, toolName) }
            };
        }

        await Task.Yield();
    }
}
