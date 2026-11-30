using Grpc.Core;
using Lari.AI.Channels.Grpc.Application;
using Lari.AI.Channels.Grpc.Configuration;
using Lari.AI.Channels.Grpc.Contracts;
using Lari.AI.Channels.Grpc.Endpoints;
using Lari.AI.Channels.Grpc.Protos;
using Lari.AI.Channels.Grpc.Tests.Infrastructure;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Identity.Auditing;
using Lari.AI.Core.Runs.Domain;
using Xunit;

namespace Lari.AI.Channels.Grpc.Tests.Application;

public sealed class GrpcChannelApplicationServiceTests
{
    private static readonly AgentRunId RunId = new(Guid.Parse("0a0b0c0d-0e0f-1a1b-1c1d-1e1f20212224"));
    private const string AgentPayload = "{\"agentId\":\"0a0b0c0d-0e0f-1a1b-1c1d-1e1f20212223\",\"input\":\"Hello agent\"}";
    private static readonly Guid AgentGuid = Guid.Parse("0a0b0c0d-0e0f-1a1b-1c1d-1e1f20212223");

    [Fact]
    public async Task ExecuteAsync_AggregatesOutputAndReportsCompletion()
    {
        var runtime = new FakeAgentRuntime(request => FakeAgentRuntime.Sequence(
            FakeAgentRuntime.OutputDelta("part-", RunId),
            FakeAgentRuntime.OutputDelta("one", RunId),
            FakeAgentRuntime.Completed(RunId)));
        var service = CreateService(runtime);

        var response = await service.ExecuteAsync(
            CreateRequest(), TestCallContext.Create("tenant-a"), TestContext.Current.CancellationToken);

        Assert.Equal("ExecuteAgent", response.EndpointName);
        Assert.Equal("part-one", response.Output);
        Assert.Equal("Completed", response.Status);
        Assert.Equal(RunId.Value.ToString(), response.RunId);
        Assert.False(string.IsNullOrWhiteSpace(response.CorrelationId));
    }

    [Fact]
    public async Task ExecuteAsync_IgnoresTheEventsOfNestedRuns()
    {
        var nested = new AgentRunId(Guid.Parse("0a0b0c0d-0e0f-1a1b-1c1d-1e1f20212225"));
        var runtime = new FakeAgentRuntime(request => FakeAgentRuntime.Sequence(
            FakeAgentRuntime.OutputDelta("root ", RunId),
            FakeAgentRuntime.OutputDelta("sub-agent text", nested),
            FakeAgentRuntime.Failed(nested, "the sub-agent failed"),
            FakeAgentRuntime.OutputDelta("done", RunId),
            FakeAgentRuntime.Completed(RunId)));
        var service = CreateService(runtime);

        var response = await service.ExecuteAsync(
            CreateRequest(), TestCallContext.Create("tenant-a"), TestContext.Current.CancellationToken);

        Assert.Equal("root done", response.Output);
        Assert.Equal("Completed", response.Status);
        Assert.Equal(string.Empty, response.ErrorMessage);
        Assert.Equal(RunId.Value.ToString(), response.RunId);
    }

    [Fact]
    public async Task ExecuteAsync_PropagatesCorrelationIdAndSessionKey()
    {
        var runtime = new FakeAgentRuntime(request => FakeAgentRuntime.Sequence(
            FakeAgentRuntime.Completed(RunId)));
        var service = CreateService(runtime);

        var response = await service.ExecuteAsync(
            CreateRequest(sessionKey: "session-9", correlationId: "corr-abc"),
            TestCallContext.Create("tenant-a"),
            TestContext.Current.CancellationToken);

        Assert.Equal("session-9", response.SessionKey);
        Assert.Equal("corr-abc", response.CorrelationId);
        Assert.Equal("conv-1", response.ConversationKey);
    }

    [Fact]
    public async Task ExecuteAsync_ForwardsTenantToRuntimeRequest()
    {
        var runtime = new FakeAgentRuntime(request => FakeAgentRuntime.Sequence(
            FakeAgentRuntime.Completed(RunId)));
        var service = CreateService(runtime);

        await service.ExecuteAsync(
            CreateRequest(), TestCallContext.Create("tenant-b"), TestContext.Current.CancellationToken);

        Assert.Equal("tenant-b", runtime.LastRequest!.TenantId);
        Assert.Equal("conv-1", runtime.LastRequest!.SessionId);
        Assert.Equal(AgentGuid, runtime.LastRequest!.AgentId.Value);
        Assert.Equal("Hello agent", runtime.LastRequest!.Input);
    }

    [Fact]
    public async Task ExecuteAsync_RunFailed_ReportsFailure()
    {
        var runtime = new FakeAgentRuntime(request => FakeAgentRuntime.Sequence(
            FakeAgentRuntime.Failed(RunId, "Model exploded.")));
        var service = CreateService(runtime);

        var response = await service.ExecuteAsync(
            CreateRequest(), TestCallContext.Create("tenant-a"), TestContext.Current.CancellationToken);

        Assert.Equal("Failed", response.Status);
        Assert.Equal("Model exploded.", response.ErrorMessage);
        Assert.Equal(RunId.Value.ToString(), response.RunId);
    }

    [Fact]
    public async Task ExecuteAsync_BudgetExceeded_ReportsBudgetExceededStatus()
    {
        var runtime = new FakeAgentRuntime(request => FakeAgentRuntime.Sequence(
            FakeAgentRuntime.BudgetExceeded(RunId, "Daily token budget exceeded.")));
        var service = CreateService(runtime);

        var response = await service.ExecuteAsync(
            CreateRequest(), TestCallContext.Create("tenant-a"), TestContext.Current.CancellationToken);

        Assert.Equal("BudgetExceeded", response.Status);
        Assert.Equal("Daily token budget exceeded.", response.ErrorMessage);
        Assert.Equal(RunId.Value.ToString(), response.RunId);
    }

    [Fact]
    public async Task ExecuteAsync_ContextLimitExceeded_ReportsFailure()
    {
        var runtime = new FakeAgentRuntime(request => FakeAgentRuntime.Sequence(
            FakeAgentRuntime.ContextLimitExceeded(RunId, "The model context limit was exceeded.")));
        var service = CreateService(runtime);

        var response = await service.ExecuteAsync(
            CreateRequest(), TestCallContext.Create("tenant-a"), TestContext.Current.CancellationToken);

        Assert.Equal("Failed", response.Status);
        Assert.Equal("The model context limit was exceeded.", response.ErrorMessage);
        Assert.Equal(RunId.Value.ToString(), response.RunId);
    }

    [Fact]
    public async Task ExecuteAsync_ToolAuthorizationDenied_ReportsAuthorizationDeniedStatus()
    {
        var runtime = new FakeAgentRuntime(request => FakeAgentRuntime.Sequence(
            FakeAgentRuntime.ToolAuthorizationDenied(RunId, "Tool 'send_email' is not authorized.")));
        var service = CreateService(runtime);

        var response = await service.ExecuteAsync(
            CreateRequest(), TestCallContext.Create("tenant-a"), TestContext.Current.CancellationToken);

        Assert.Equal("AuthorizationDenied", response.Status);
        Assert.Equal("Tool 'send_email' is not authorized.", response.ErrorMessage);
        Assert.Equal(RunId.Value.ToString(), response.RunId);
    }

    [Fact]
    public async Task ExecuteAsync_ApprovalRequested_ReportsApprovalRequiredStatus()
    {
        var runtime = new FakeAgentRuntime(request => FakeAgentRuntime.Sequence(
            FakeAgentRuntime.ApprovalRequested(RunId, "Approval required before executing 'refund'.")));
        var service = CreateService(runtime);

        var response = await service.ExecuteAsync(
            CreateRequest(), TestCallContext.Create("tenant-a"), TestContext.Current.CancellationToken);

        Assert.Equal("ApprovalRequired", response.Status);
        Assert.Equal("Approval required before executing 'refund'.", response.ErrorMessage);
        Assert.Equal(RunId.Value.ToString(), response.RunId);
    }

    [Fact]
    public async Task ExecuteAsync_OutputOnlyRun_ReportsRunIdFromOutputDeltas()
    {
        var runtime = new FakeAgentRuntime(request => FakeAgentRuntime.Sequence(
            FakeAgentRuntime.OutputDelta("streamed ", RunId),
            FakeAgentRuntime.OutputDelta("output", RunId)));
        var service = CreateService(runtime);

        var response = await service.ExecuteAsync(
            CreateRequest(), TestCallContext.Create("tenant-a"), TestContext.Current.CancellationToken);

        Assert.Equal("streamed output", response.Output);
        Assert.Equal(RunId.Value.ToString(), response.RunId);
    }

    [Fact]
    public async Task ExecuteStreamAsync_BudgetExceeded_ResultReportsBudgetExceeded()
    {
        var runtime = new FakeAgentRuntime(request => FakeAgentRuntime.Sequence(
            FakeAgentRuntime.BudgetExceeded(RunId, "Daily token budget exceeded.")));
        var service = CreateService(runtime);

        var events = await CollectAsync(service.ExecuteStreamAsync(
            CreateRequest(), TestCallContext.Create("tenant-a"), TestContext.Current.CancellationToken));

        Assert.Equal(3, events.Count);
        Assert.Equal(GrpcStreamEvent.EventOneofCase.Meta, events[0].EventCase);
        Assert.Equal(GrpcStreamEvent.EventOneofCase.None, events[1].EventCase);
        Assert.Equal("BudgetExceeded", events[1].AgentEvent.Type);
        Assert.Equal(GrpcStreamEvent.EventOneofCase.Result, events[2].EventCase);
        Assert.Equal("BudgetExceeded", events[2].Result.Status);
        Assert.Equal("Daily token budget exceeded.", events[2].Result.ErrorMessage);
        Assert.Equal(RunId.Value.ToString(), events[2].Result.RunId);
    }

    [Fact]
    public async Task ExecuteStreamAsync_ContextLimitExceeded_ResultReportsFailure()
    {
        var runtime = new FakeAgentRuntime(request => FakeAgentRuntime.Sequence(
            FakeAgentRuntime.ContextLimitExceeded(RunId, "The model context limit was exceeded.")));
        var service = CreateService(runtime);

        var events = await CollectAsync(service.ExecuteStreamAsync(
            CreateRequest(), TestCallContext.Create("tenant-a"), TestContext.Current.CancellationToken));

        Assert.Equal(3, events.Count);
        Assert.Equal("ContextLimitExceeded", events[1].AgentEvent.Type);
        Assert.Equal("Failed", events[2].Result.Status);
        Assert.Equal("The model context limit was exceeded.", events[2].Result.ErrorMessage);
    }

    [Fact]
    public async Task ExecuteStreamAsync_OutputOnlyRun_MetaAndResultCarryRunId()
    {
        var runtime = new FakeAgentRuntime(request => FakeAgentRuntime.Sequence(
            FakeAgentRuntime.OutputDelta("hello", RunId)));
        var service = CreateService(runtime);

        var events = await CollectAsync(service.ExecuteStreamAsync(
            CreateRequest(), TestCallContext.Create("tenant-a"), TestContext.Current.CancellationToken));

        Assert.Equal(3, events.Count);
        Assert.Equal(GrpcStreamEvent.EventOneofCase.Meta, events[0].EventCase);
        Assert.Equal(RunId.Value.ToString(), events[0].Meta.RunId);
        Assert.Equal(GrpcStreamEvent.EventOneofCase.OutputDelta, events[1].EventCase);
        Assert.Equal(GrpcStreamEvent.EventOneofCase.Result, events[2].EventCase);
        Assert.Equal(RunId.Value.ToString(), events[2].Result.RunId);
    }

    [Fact]
    public async Task ExecuteAsync_MissingEndpoint_ThrowsEndpointNotFound()
    {
        var service = CreateService(new FakeAgentRuntime(request => FakeAgentRuntime.Sequence()));

        var exception = await Assert.ThrowsAsync<GrpcChannelException>(
            () => service.ExecuteAsync(
                CreateRequest(endpointName: "Missing"), TestCallContext.Create("tenant-a"),
                TestContext.Current.CancellationToken));

        Assert.Equal(GrpcChannelErrorCodes.EndpointNotFound, exception.Code);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task ExecuteAsync_MissingEndpointName_ThrowsInvalidRequest(string endpointName)
    {
        var service = CreateService(new FakeAgentRuntime(request => FakeAgentRuntime.Sequence()));

        var exception = await Assert.ThrowsAsync<GrpcChannelException>(
            () => service.ExecuteAsync(
                CreateRequest(endpointName: endpointName), TestCallContext.Create("tenant-a"),
                TestContext.Current.CancellationToken));

        Assert.Equal(GrpcChannelErrorCodes.InvalidRequest, exception.Code);
    }

    [Fact]
    public async Task ExecuteAsync_MissingConversationKey_ThrowsInvalidRequest()
    {
        var service = CreateService(new FakeAgentRuntime(request => FakeAgentRuntime.Sequence()));

        var exception = await Assert.ThrowsAsync<GrpcChannelException>(
            () => service.ExecuteAsync(
                CreateRequest(conversationKey: string.Empty), TestCallContext.Create("tenant-a"),
                TestContext.Current.CancellationToken));

        Assert.Equal(GrpcChannelErrorCodes.InvalidRequest, exception.Code);
    }

    [Fact]
    public async Task ExecuteAsync_InvalidPayloadJson_ThrowsInvalidRequest()
    {
        var service = CreateService(new FakeAgentRuntime(request => FakeAgentRuntime.Sequence()));

        var exception = await Assert.ThrowsAsync<GrpcChannelException>(
            () => service.ExecuteAsync(
                CreateRequest(payload: "{not json"), TestCallContext.Create("tenant-a"),
                TestContext.Current.CancellationToken));

        Assert.Equal(GrpcChannelErrorCodes.InvalidRequest, exception.Code);
    }

    [Fact]
    public async Task ExecuteAsync_OversizedPayload_ThrowsInvalidRequest()
    {
        var service = CreateService(
            new FakeAgentRuntime(request => FakeAgentRuntime.Sequence()),
            options => options.MaxReceiveMessageSize = 64);

        var exception = await Assert.ThrowsAsync<GrpcChannelException>(
            () => service.ExecuteAsync(
                CreateRequest(payload: "{" + new string('x', 256) + "}"),
                TestCallContext.Create("tenant-a"),
                TestContext.Current.CancellationToken));

        Assert.Equal(GrpcChannelErrorCodes.InvalidRequest, exception.Code);
    }

    [Fact]
    public async Task ExecuteAsync_MissingToken_ThrowsUnauthenticated()
    {
        var service = CreateService(new FakeAgentRuntime(request => FakeAgentRuntime.Sequence()));

        var exception = await Assert.ThrowsAsync<RpcException>(
            () => service.ExecuteAsync(
                CreateRequest(), TestCallContext.WithoutCredentials(), TestContext.Current.CancellationToken));

        Assert.Equal(StatusCode.Unauthenticated, exception.StatusCode);
    }

    [Fact]
    public async Task ExecuteAsync_UnknownToken_ThrowsUnauthenticated()
    {
        var service = CreateService(new FakeAgentRuntime(request => FakeAgentRuntime.Sequence()));
        var context = TestCallContext.WithHeaders(new Metadata
        {
            { ServiceTokenTenantResolver.AuthorizationHeaderName, "Bearer not-a-configured-token" }
        });

        var exception = await Assert.ThrowsAsync<RpcException>(
            () => service.ExecuteAsync(CreateRequest(), context, TestContext.Current.CancellationToken));

        Assert.Equal(StatusCode.Unauthenticated, exception.StatusCode);
    }

    [Fact]
    public async Task ExecuteAsync_TokenForTenantA_CannotActForTenantBViaTenantHeader()
    {
        var runtime = new FakeAgentRuntime(request => FakeAgentRuntime.Sequence(FakeAgentRuntime.Completed(RunId)));
        var service = CreateService(runtime);
        var context = TestCallContext.WithHeaders(new Metadata
        {
            { ServiceTokenTenantResolver.AuthorizationHeaderName, $"Bearer {TestCallContext.TokenFor("tenant-a")}" },
            { "lari-tenant-id", "tenant-b" }
        });

        await service.ExecuteAsync(CreateRequest(), context, TestContext.Current.CancellationToken);

        Assert.Equal("tenant-a", runtime.LastRequest!.TenantId);
    }

    [Fact]
    public async Task ExecuteStreamAsync_EmitsMetaThenDeltasThenResult()
    {
        var runtime = new FakeAgentRuntime(request => FakeAgentRuntime.Sequence(
            FakeAgentRuntime.OutputDelta("hello ", RunId),
            FakeAgentRuntime.OutputDelta("world", RunId),
            FakeAgentRuntime.Completed(RunId)));
        var service = CreateService(runtime);

        var events = await CollectAsync(service.ExecuteStreamAsync(
            CreateRequest(correlationId: "corr-stream"),
            TestCallContext.Create("tenant-a"),
            TestContext.Current.CancellationToken));

        Assert.Equal(5, events.Count);
        Assert.Equal(GrpcStreamEvent.EventOneofCase.Meta, events[0].EventCase);
        Assert.Equal("corr-stream", events[0].Meta.CorrelationId);
        Assert.Equal(RunId.Value.ToString(), events[0].Meta.RunId);

        Assert.Equal(GrpcStreamEvent.EventOneofCase.OutputDelta, events[1].EventCase);
        Assert.Equal("hello ", events[1].OutputDelta.Text);
        Assert.Equal(GrpcStreamEvent.EventOneofCase.OutputDelta, events[2].EventCase);
        Assert.Equal("world", events[2].OutputDelta.Text);

        Assert.Equal(GrpcStreamEvent.EventOneofCase.None, events[3].EventCase);
        Assert.Equal("RunCompleted", events[3].AgentEvent.Type);
        Assert.Equal(GrpcStreamEvent.EventOneofCase.Result, events[4].EventCase);
        Assert.Equal("hello world", events[4].Result.Output);
        Assert.Equal("Completed", events[4].Result.Status);
        Assert.Equal(RunId.Value.ToString(), events[4].Result.RunId);
    }

    [Fact]
    public async Task ExecuteStreamAsync_StreamingDisabled_ThrowsStreamingDisabled()
    {
        var service = CreateService(
            new FakeAgentRuntime(request => FakeAgentRuntime.Sequence()),
            options => options.EnableStreaming = false);

        var exception = await Assert.ThrowsAsync<GrpcChannelException>(async () =>
        {
            await foreach (var _ in service.ExecuteStreamAsync(
                               CreateRequest(), TestCallContext.Create("tenant-a"),
                               TestContext.Current.CancellationToken))
            {
            }
        });

        Assert.Equal(GrpcChannelErrorCodes.StreamingDisabled, exception.Code);
    }

    [Fact]
    public async Task ExecuteStreamAsync_NonStreamingEndpoint_ThrowsInvalidRequest()
    {
        var unaryOnly = new UnaryOnlyEndpoint(new DefaultGrpcRuntimeExecutor(
            new FakeAgentRuntime(request => FakeAgentRuntime.Sequence())));
        var options = new GrpcChannelOptions();
        var service = new GrpcChannelApplicationService(
            new GrpcEndpointRegistry([unaryOnly]),
            new ServiceTokenTenantResolver(TestCallContext.Options),
            options);

        var exception = await Assert.ThrowsAsync<GrpcChannelException>(async () =>
        {
            await foreach (var _ in service.ExecuteStreamAsync(
                               CreateRequest(endpointName: unaryOnly.Name),
                               TestCallContext.Create("tenant-a"),
                               TestContext.Current.CancellationToken))
            {
            }
        });

        Assert.Equal(GrpcChannelErrorCodes.InvalidRequest, exception.Code);
    }

    [Fact]
    public void ListEndpoints_ReturnsRegisteredEndpoints()
    {
        var service = CreateService(new FakeAgentRuntime(request => FakeAgentRuntime.Sequence()));

        var response = service.ListEndpoints();

        var info = Assert.Single(response.Endpoints);
        Assert.Equal("ExecuteAgent", info.Name);
        Assert.True(info.SupportsUnary);
        Assert.True(info.SupportsStreaming);
    }

    [Fact]
    public void GetEndpointMetadata_ReturnsEndpointInfo()
    {
        var service = CreateService(new FakeAgentRuntime(request => FakeAgentRuntime.Sequence()));

        var response = service.GetEndpointMetadata("ExecuteAgent");

        Assert.Equal("ExecuteAgent", response.Endpoint.Name);
        Assert.True(response.Endpoint.SupportsStreaming);
    }

    [Fact]
    public void GetEndpointMetadata_MissingEndpoint_ThrowsEndpointNotFound()
    {
        var service = CreateService(new FakeAgentRuntime(request => FakeAgentRuntime.Sequence()));

        var exception = Assert.Throws<GrpcChannelException>(
            () => service.GetEndpointMetadata("Missing"));

        Assert.Equal(GrpcChannelErrorCodes.EndpointNotFound, exception.Code);
    }

    [Fact]
    public async Task ExecuteAsync_WhenAuditStoreWired_RecordsExecutionAuditEntry()
    {
        var audit = new RecordingSecurityAuditStore();
        var runtime = new FakeAgentRuntime(request => FakeAgentRuntime.Sequence(
            FakeAgentRuntime.OutputDelta("done", RunId),
            FakeAgentRuntime.Completed(RunId)));
        var service = CreateService(runtime, auditStore: audit);

        await service.ExecuteAsync(
            CreateRequest(correlationId: "corr-audit", sessionKey: "session-7"),
            TestCallContext.Create("tenant-a"),
            TestContext.Current.CancellationToken);

        var entry = Assert.Single(audit.Entries);
        Assert.Equal("tenant-a", entry.TenantId);
        Assert.Equal("grpc:ExecuteAgent", entry.Identifier);
        Assert.Equal(SecurityAuditAction.ExecutionSucceeded, entry.Action);
        Assert.Contains("CorrelationId=corr-audit", entry.Detail);
        Assert.Contains("SessionKey=session-7", entry.Detail);
        Assert.Contains($"RunId={RunId.Value}", entry.Detail);
        Assert.Contains("Status=Completed", entry.Detail);
    }

    [Fact]
    public async Task ExecuteAsync_BudgetExceededAuditedAsFailed()
    {
        var audit = new RecordingSecurityAuditStore();
        var runtime = new FakeAgentRuntime(request => FakeAgentRuntime.Sequence(
            FakeAgentRuntime.BudgetExceeded(RunId, "Daily token budget exceeded.")));
        var service = CreateService(runtime, auditStore: audit);

        await service.ExecuteAsync(
            CreateRequest(), TestCallContext.Create("tenant-a"), TestContext.Current.CancellationToken);

        var entry = Assert.Single(audit.Entries);
        Assert.Equal(SecurityAuditAction.ExecutionFailed, entry.Action);
        Assert.Contains("Status=BudgetExceeded", entry.Detail);
        Assert.Contains("Error=Daily token budget exceeded.", entry.Detail);
    }

    [Fact]
    public async Task ExecuteStreamAsync_WhenAuditStoreWired_RecordsExecutionAuditEntry()
    {
        var audit = new RecordingSecurityAuditStore();
        var runtime = new FakeAgentRuntime(request => FakeAgentRuntime.Sequence(
            FakeAgentRuntime.OutputDelta("streamed", RunId),
            FakeAgentRuntime.Completed(RunId)));
        var service = CreateService(runtime, auditStore: audit);

        await foreach (var _ in service.ExecuteStreamAsync(
                           CreateRequest(), TestCallContext.Create("tenant-a"),
                           TestContext.Current.CancellationToken))
        {
        }

        var entry = Assert.Single(audit.Entries);
        Assert.Equal("tenant-a", entry.TenantId);
        Assert.Equal("grpc:ExecuteAgent", entry.Identifier);
        Assert.Equal(SecurityAuditAction.ExecutionSucceeded, entry.Action);
        Assert.Contains("Status=Completed", entry.Detail);
    }

    [Fact]
    public async Task ExecuteAsync_NoAuditStoreWired_DoesNotThrow()
    {
        var runtime = new FakeAgentRuntime(request => FakeAgentRuntime.Sequence(
            FakeAgentRuntime.Completed(RunId)));
        var service = CreateService(runtime);

        var response = await service.ExecuteAsync(
            CreateRequest(), TestCallContext.Create("tenant-a"), TestContext.Current.CancellationToken);

        Assert.Equal("Completed", response.Status);
    }

    private static GrpcChannelApplicationService CreateService(
        FakeAgentRuntime runtime,
        Action<GrpcChannelOptions>? configureOptions = null,
        RecordingSecurityAuditStore? auditStore = null)
    {
        var options = new GrpcChannelOptions();
        configureOptions?.Invoke(options);

        var executor = new DefaultGrpcRuntimeExecutor(runtime);
        var endpoint = new ExecuteAgentEndpoint(executor);
        var registry = new GrpcEndpointRegistry([endpoint]);

        return new GrpcChannelApplicationService(
            registry, new ServiceTokenTenantResolver(TestCallContext.Options), options,
            auditStore is null ? null : [auditStore]);
    }

    private static GrpcExecuteRequest CreateRequest(
        string payload = AgentPayload,
        string? endpointName = "ExecuteAgent",
        string conversationKey = "conv-1",
        string? sessionKey = null,
        string? correlationId = null)
        => new()
        {
            EndpointName = endpointName,
            ConversationKey = conversationKey,
            SessionKey = sessionKey ?? string.Empty,
            CorrelationId = correlationId ?? string.Empty,
            Payload = payload,
        };

    private static async Task<List<GrpcStreamEvent>> CollectAsync(IAsyncEnumerable<GrpcStreamEvent> source)
    {
        var events = new List<GrpcStreamEvent>();
        await foreach (var @event in source)
        {
            events.Add(@event);
        }

        return events;
    }

    private sealed class UnaryOnlyEndpoint(IGrpcRuntimeExecutor executor) : IGrpcAgentExecutionEndpoint
    {
        public string Name => "UnaryOnly";
        public string? Description => "Test endpoint without streaming support.";
        public bool SupportsStreaming => false;

        public ValueTask<GrpcEndpointExecutionPlan> BuildPlanAsync(
            GrpcEndpointExecutionContext context,
            CancellationToken cancellationToken)
        {
            var plan = new GrpcEndpointExecutionPlan(
                new AgentId(AgentGuid),
                "unary input",
                context.TenantId,
                context.ConversationKey,
                context.SessionKey,
                context.CorrelationId);
            return ValueTask.FromResult(plan);
        }

        public IAsyncEnumerable<AgentRunEvent> ExecuteAsync(
            GrpcEndpointExecutionPlan plan,
            CancellationToken cancellationToken)
            => executor.ExecuteAsync(plan, cancellationToken);
    }
}
