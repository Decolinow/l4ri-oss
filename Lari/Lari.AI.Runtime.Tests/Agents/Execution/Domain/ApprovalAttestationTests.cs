using System.Text.Json;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Tests.Agents.Execution.Faults;
using Lari.AI.Runtime.Conversations.Infrastructure.InMemory;
using Lari.AI.Runtime.Providers.Application;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Lari.AI.Runtime.Tools.Infrastructure.InMemory;
using Microsoft.Extensions.AI;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Execution.Domain;

/// <summary>A tool with an approval requirement only runs with the statements a person made.</summary>
public sealed class ApprovalAttestationTests
{
    private static readonly ApprovalRequirement Requirement = new(
        "Confirm the rights to this picture",
        [
            new ApprovalField("rightsConfirmed", "I hold the rights to it", ApprovalFieldType.Boolean),
            new ApprovalField("subjectKind", "Who is in it", ApprovalFieldType.Choice)
            {
                Options = [new("self", "Me"), new("synthetic", "Nobody real")]
            }
        ])
    {
        TermsVersion = "1"
    };

    private static readonly Dictionary<string, string> Accepted = new() { ["rightsConfirmed"] = "true", ["subjectKind"] = "self" };

    [Fact]
    public async Task RunAsync_PausesAndSendsTheRequirement_EvenWithoutRequiresApproval()
    {
        var fixture = Fixture.Create();

        var events = await fixture.RunAsync();

        var request = Assert.Single(events, e => e.Type == AgentRunEventType.ApprovalRequested);
        var data = JsonSerializer.SerializeToElement(request.Data).GetProperty("approvalRequirement");
        Assert.Equal(Requirement.TermsHash, data.GetProperty("termsHash").GetString());
        Assert.Equal("Boolean", data.GetProperty("fields")[0].GetProperty("type").GetString());
        Assert.Empty(fixture.Invoker.Contexts);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("0", true)]
    [InlineData("0,2", true)]
    [InlineData("", false)]
    [InlineData("0,", false)]
    [InlineData("-1", false)]
    [InlineData("all", false)]
    public void Validate_ItemsField_AcceptsDroppedIndexesAndIsNeverRequired(string? value, bool accepted)
    {
        var requirement = new ApprovalRequirement("Review", [new ApprovalField("facts", "Facts", ApprovalFieldType.Items)]);
        var values = value is null ? null : new Dictionary<string, string> { ["facts"] = value };

        Assert.Equal(accepted, requirement.Validate(values).Count == 0);
    }

    public static TheoryData<Dictionary<string, string>?> Refused => new()
    {
        (Dictionary<string, string>?)null,
        new Dictionary<string, string> { ["rightsConfirmed"] = "false", ["subjectKind"] = "self" },
        new Dictionary<string, string> { ["rightsConfirmed"] = "true" },
        new Dictionary<string, string> { ["rightsConfirmed"] = "true", ["subjectKind"] = "celebrity" },
        new Dictionary<string, string> { ["rightsConfirmed"] = "true", ["subjectKind"] = "self", ["termsHash"] = "forged" }
    };

    [Theory]
    [MemberData(nameof(Refused))]
    public async Task ApproveToolAsync_WithoutValidStatements_IsRefusedAndNothingIsRecorded(Dictionary<string, string>? values)
    {
        var fixture = Fixture.Create();
        var runId = (await fixture.RunAsync())[0].RunId;

        await Assert.ThrowsAsync<ApprovalAttestationException>(() => fixture.Runtime.ApproveToolAsync(
            runId, string.Empty, "call-1", "approver-1", values, TestContext.Current.CancellationToken));

        var run = (await fixture.RunStore.GetAsync(runId, string.Empty, TestContext.Current.CancellationToken))!;
        Assert.Equal(AgentRunState.WaitingForApproval, run.State);
        Assert.Null(run.ToolCallCheckpoint!.ApprovalGranted);
        Assert.Empty(fixture.Invoker.Contexts);
    }

    [Fact]
    public async Task ApproveToolAsync_WithStatements_HandsThemToTheTool()
    {
        var fixture = Fixture.Create();
        var runId = (await fixture.RunAsync())[0].RunId;

        await fixture.Runtime.ApproveToolAsync(
            runId, string.Empty, "call-1", "approver-1", Accepted, TestContext.Current.CancellationToken);
        await fixture.ResumeAsync(runId);

        var context = Assert.Single(fixture.Invoker.Contexts);
        Assert.Equal("approver-1", context.ApprovedBy);
        Assert.Equal("true", context.ApprovalMetadata!["rightsConfirmed"]);
        Assert.Equal("self", context.ApprovalMetadata["subjectKind"]);
        Assert.Equal(Requirement.TermsHash, context.ApprovalMetadata["termsHash"]);
        Assert.Equal("1", context.ApprovalMetadata["termsVersion"]);
    }

    [Fact]
    public async Task ResumeAsync_RightAfterTheDecisionIsRecorded_HandsTheStatementsToTheTool()
    {
        var fixture = Fixture.Create();
        var runId = (await fixture.RunAsync())[0].RunId;
        fixture.Store.AfterDecision = () => fixture.ResumeAsync(runId);

        await fixture.Runtime.ApproveToolAsync(
            runId, string.Empty, "call-1", "approver-1", Accepted, TestContext.Current.CancellationToken);

        var context = Assert.Single(fixture.Invoker.Contexts);
        Assert.Equal("approver-1", context.ApprovedBy);
        Assert.Equal("true", context.ApprovalMetadata!["rightsConfirmed"]);
    }

    [Fact]
    public async Task ApproveToolAsync_WhenTheRunPausesAgainMeanwhile_LeavesTheNewPauseUntouched()
    {
        var fixture = Fixture.Create(pausingCalls: 2);
        var runId = (await fixture.RunAsync())[0].RunId;
        fixture.Store.AfterDecision = () => fixture.ResumeAsync(runId);

        await fixture.Runtime.ApproveToolAsync(
            runId, string.Empty, "call-1", "approver-1", Accepted, TestContext.Current.CancellationToken);

        var checkpoint = (await fixture.RunStore.GetAsync(runId, string.Empty, TestContext.Current.CancellationToken))!.ToolCallCheckpoint!;
        Assert.Equal("call-2", checkpoint.WaitingForApprovalCallId);
        Assert.Null(checkpoint.ApprovalGranted);
        Assert.Null(checkpoint.ApprovalDecidedBy);
        Assert.Null(checkpoint.ApprovalValues);
    }

    [Fact]
    public async Task ResumeAsync_AfterAPlainYesRecordedOnTheStore_DoesNotRunTheTool()
    {
        var fixture = Fixture.Create();
        var runId = (await fixture.RunAsync())[0].RunId;

        // A path that skips the runtime's decision methods records no statements.
        await fixture.RunStore.TryDecideToolCallAsync(
            runId, string.Empty, "call-1", approved: true, cancellationToken: TestContext.Current.CancellationToken);
        await fixture.ResumeAsync(runId);

        Assert.Empty(fixture.Invoker.Contexts);
    }

    [Fact]
    public async Task ApproveToolAsync_WithValuesForAToolThatDeclaresNone_IsRefused()
    {
        var fixture = Fixture.Create(new ToolDescriptor("Publish", "Publishes", []) { RequiresApproval = true });
        var runId = (await fixture.RunAsync())[0].RunId;

        await Assert.ThrowsAsync<ApprovalAttestationException>(() => fixture.Runtime.ApproveToolAsync(
            runId, string.Empty, "call-1", "approver-1", Accepted, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task RegisterAsync_ReadsTheRequirementNamedByTheAttribute()
    {
        var registry = new InMemoryToolRegistry();
        await registry.RegisterAsync(new AttestedTools(), cancellationToken: TestContext.Current.CancellationToken);

        var descriptor = await registry.GetDescriptorAsync("animate", TestContext.Current.CancellationToken);

        Assert.Equal(Requirement.TermsHash, descriptor!.ApprovalRequirement!.TermsHash);
        Assert.True(descriptor.EffectiveRequiresApproval);
    }

    [Fact]
    public async Task RegisterAsync_BackgroundToolWithARequirement_IsRefused()
    {
        var registry = new InMemoryToolRegistry();

        await Assert.ThrowsAsync<InvalidOperationException>(async () => await registry.RegisterAsync(
            new BackgroundAttestedTools(), cancellationToken: TestContext.Current.CancellationToken));
    }

    private sealed class Source : IApprovalRequirementSource
    {
        public ApprovalRequirement Requirement => ApprovalAttestationTests.Requirement;
    }

    public sealed class AttestedTools
    {
        [LariTool("animate", ApprovalRequirement = typeof(Source))]
        public string Animate() => "ok";
    }

    public sealed class BackgroundAttestedTools
    {
        [LariTool("animate_later", ApprovalRequirement = typeof(Source), ExecutionMode = ToolExecutionMode.Background)]
        public string Animate() => "ok";
    }

    private sealed class CapturingInvoker : IToolInvoker
    {
        public List<ToolInvocationContext> Contexts { get; } = [];

        public ValueTask<ToolInvocationResult> InvokeAsync(ToolInvocationContext context, CancellationToken cancellationToken = default)
        {
            Contexts.Add(context);
            return ValueTask.FromResult(new ToolInvocationResult(context.ToolUseId, "ok"));
        }
    }

    private sealed record Fixture(
        InMemoryAgentRuntime Runtime, InMemoryRunStore RunStore, FaultyRunStore Store, CapturingInvoker Invoker, AgentId AgentId)
    {
        public static Fixture Create(ToolDescriptor? tool = null, int pausingCalls = 1)
        {
            var registry = new InMemoryAgentRegistry();
            var agent = AgentDefinitions.CreateDefault("Attesting", "Desc", "System Prompt") with
            {
                Tools = new List<ToolDescriptor>
                {
                    tool ?? new ToolDescriptor("Publish", "Publishes", []) { ApprovalRequirement = Requirement }
                }
            };
            registry.Register(agent);

            var turns = new Queue<IAsyncEnumerable<ChatResponseUpdate>>(
            [
                .. Enumerable.Range(1, pausingCalls).Select(i => Update(new FunctionCallContent($"call-{i}", "Publish"))),
                Update(new TextContent("done"))
            ]);
            var client = new Mock<IChatClient>();
            client.Setup(c => c.GetStreamingResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()))
                .Returns(() => turns.Dequeue());

            var runStore = new InMemoryRunStore();
            var store = new FaultyRunStore(runStore, new FaultPlan());
            var chatStore = new InMemoryChatStore();
            var invoker = new CapturingInvoker();
            var runtime = new InMemoryAgentRuntime(
                agentRegistry: registry,
                chatClientProvider: new DefaultChatClientProvider(client.Object),
                toolInvoker: invoker,
                runStore: store,
                sessionStore: chatStore,
                messageStore: chatStore);
            return new Fixture(runtime, runStore, store, invoker, agent.Id);
        }

        public async Task<List<AgentRunEvent>> RunAsync()
            => await Runtime.RunAsync(
                    new AgentRunRequest(AgentId, "go") { TenantId = string.Empty, SessionId = Guid.NewGuid().ToString() },
                    cancellationToken: TestContext.Current.CancellationToken)
                .ToListAsync(TestContext.Current.CancellationToken);

        public async Task ResumeAsync(AgentRunId runId)
            => await Runtime.ResumeAsync(runId, string.Empty, cancellationToken: TestContext.Current.CancellationToken)
                .ToListAsync(TestContext.Current.CancellationToken);

        private static async IAsyncEnumerable<ChatResponseUpdate> Update(AIContent content)
        {
            yield return new ChatResponseUpdate { Contents = { content } };
            await Task.Yield();
        }
    }
}
