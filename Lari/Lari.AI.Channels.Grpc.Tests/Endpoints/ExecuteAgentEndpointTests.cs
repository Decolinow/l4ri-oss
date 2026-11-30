using System.Text.Json.Nodes;
using Lari.AI.Channels.Grpc.Application;
using Lari.AI.Channels.Grpc.Contracts;
using Lari.AI.Channels.Grpc.Endpoints;
using Lari.AI.Channels.Grpc.Tests.Infrastructure;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Runs.Domain;
using Xunit;

namespace Lari.AI.Channels.Grpc.Tests.Endpoints;

public sealed class ExecuteAgentEndpointTests
{
    private static readonly Guid AgentGuid = Guid.Parse("0a0b0c0d-0e0f-1a1b-1c1d-1e1f20212223");
    private static readonly AgentId Agent = new(AgentGuid);
    private static readonly AgentRunId RunId = new(Guid.Parse("0a0b0c0d-0e0f-1a1b-1c1d-1e1f20212224"));

    [Fact]
    public void Name_AndCapabilities_AreStable()
    {
        var endpoint = CreateEndpoint();

        Assert.Equal("ExecuteAgent", endpoint.Name);
        Assert.True(endpoint.SupportsStreaming);
        Assert.False(string.IsNullOrWhiteSpace(endpoint.Description));
    }

    [Fact]
    public async Task BuildPlanAsync_ProjectsPayloadIntoPlan()
    {
        var endpoint = CreateEndpoint();
        var context = CreateContext(
            payload: $"{{\"agentId\":\"{AgentGuid}\",\"input\":\"Hello agent\"}}",
            tenantId: "tenant-a",
            conversationKey: "conv-1",
            sessionKey: "session-1",
            correlationId: "corr-1");

        var plan = await endpoint.BuildPlanAsync(context, TestContext.Current.CancellationToken);

        Assert.Equal(Agent, plan.AgentId);
        Assert.Equal("Hello agent", plan.Input);
        Assert.Equal("tenant-a", plan.TenantId);
        Assert.Equal("conv-1", plan.ConversationKey);
        Assert.Equal("session-1", plan.SessionKey);
        Assert.Equal("corr-1", plan.CorrelationId);
    }

    [Fact]
    public async Task BuildPlanAsync_AllowsNullSessionAndCorrelation()
    {
        var endpoint = CreateEndpoint();
        var context = CreateContext(
            payload: $"{{\"agentId\":\"{AgentGuid}\",\"input\":\"Hi\"}}",
            tenantId: "tenant-a",
            conversationKey: "conv-1",
            sessionKey: null,
            correlationId: null);

        var plan = await endpoint.BuildPlanAsync(context, TestContext.Current.CancellationToken);

        Assert.Null(plan.SessionKey);
        Assert.Null(plan.CorrelationId);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("\"text\"")]
    [InlineData("42")]
    public async Task BuildPlanAsync_RejectsNonObjectPayload(string payload)
    {
        var endpoint = CreateEndpoint();
        var context = CreateContext(payload, tenantId: "tenant-a", conversationKey: "conv-1");

        var exception = await Assert.ThrowsAsync<GrpcChannelException>(
            () => endpoint.BuildPlanAsync(context, TestContext.Current.CancellationToken).AsTask());

        Assert.Equal(GrpcChannelErrorCodes.InvalidRequest, exception.Code);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"input\":\"Hi\"}")]
    [InlineData("{\"agentId\":\"not-a-guid\",\"input\":\"Hi\"}")]
    [InlineData("{\"agentId\":42,\"input\":\"Hi\"}")]
    [InlineData("{\"agentId\":\"0a0b0c0d-0e0f-1a1b-1c1d-1e1f20212223\"}")]
    [InlineData("{\"agentId\":\"0a0b0c0d-0e0f-1a1b-1c1d-1e1f20212223\",\"input\":\"\"}")]
    public async Task BuildPlanAsync_RejectsMissingOrInvalidAgentIdOrInput(string payload)
    {
        var endpoint = CreateEndpoint();
        var context = CreateContext(payload, tenantId: "tenant-a", conversationKey: "conv-1");

        var exception = await Assert.ThrowsAsync<GrpcChannelException>(
            () => endpoint.BuildPlanAsync(context, TestContext.Current.CancellationToken).AsTask());

        Assert.Equal(GrpcChannelErrorCodes.InvalidRequest, exception.Code);
    }

    [Fact]
    public async Task ExecuteAsync_DelegatesToRuntimeExecutor()
    {
        var events = FakeAgentRuntime.Sequence(
            FakeAgentRuntime.OutputDelta("part1", RunId),
            FakeAgentRuntime.Completed(RunId));
        var executor = new RecordingExecutor(events);
        var endpoint = new ExecuteAgentEndpoint(executor);
        var plan = new GrpcEndpointExecutionPlan(
            Agent, "Hi", "tenant-a", "conv-1", null, null);

        var result = await CollectAsync(
            endpoint.ExecuteAsync(plan, TestContext.Current.CancellationToken));

        Assert.Equal(["part1", "Run completed."], result.Select(@event => @event.Message));
        Assert.Same(plan, executor.Plan);
    }

    private static ExecuteAgentEndpoint CreateEndpoint()
        => new(new RecordingExecutor(
            FakeAgentRuntime.Sequence(FakeAgentRuntime.Completed(RunId))));

    private static GrpcEndpointExecutionContext CreateContext(
        string payload,
        string tenantId,
        string conversationKey,
        string? sessionKey = null,
        string? correlationId = null)
        => new(
            tenantId,
            "ExecuteAgent",
            conversationKey,
            sessionKey,
            correlationId,
            JsonNode.Parse(payload),
            null);

    private static async Task<List<AgentRunEvent>> CollectAsync(IAsyncEnumerable<AgentRunEvent> source)
    {
        var events = new List<AgentRunEvent>();
        await foreach (var @event in source)
        {
            events.Add(@event);
        }

        return events;
    }

    private sealed class RecordingExecutor(IAsyncEnumerable<AgentRunEvent> events) : IGrpcRuntimeExecutor
    {
        public GrpcEndpointExecutionPlan? Plan { get; private set; }

        public IAsyncEnumerable<AgentRunEvent> ExecuteAsync(
            GrpcEndpointExecutionPlan plan,
            CancellationToken cancellationToken)
        {
            Plan = plan;
            return events;
        }
    }
}
