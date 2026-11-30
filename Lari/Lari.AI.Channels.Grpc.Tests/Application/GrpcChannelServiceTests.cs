using Grpc.Core;
using Lari.AI.Channels.Grpc.Application;
using Lari.AI.Channels.Grpc.Configuration;
using Lari.AI.Channels.Grpc.Endpoints;
using Lari.AI.Channels.Grpc.Protos;
using Lari.AI.Channels.Grpc.Tests.Infrastructure;
using Lari.AI.Core.Runs.Domain;
using Xunit;

namespace Lari.AI.Channels.Grpc.Tests.Application;

public sealed class GrpcChannelServiceTests
{
    private static readonly AgentRunId RunId = new(Guid.Parse("0a0b0c0d-0e0f-1a1b-1c1d-1e1f20212224"));
    private const string AgentPayload = "{\"agentId\":\"0a0b0c0d-0e0f-1a1b-1c1d-1e1f20212223\",\"input\":\"Hello\"}";
    [Fact]
    public async Task Execute_MissingEndpoint_MapsToNotFound()
    {
        var service = new GrpcChannelService(CreateEmptyService());

        var exception = await Assert.ThrowsAsync<RpcException>(
            () => service.Execute(
                CreateRequest(endpointName: "Missing"),
                TestCallContext.Create("tenant-a")));

        Assert.Equal(StatusCode.NotFound, exception.StatusCode);
    }

    [Fact]
    public async Task Execute_InvalidPayload_MapsToInvalidArgument()
    {
        var service = new GrpcChannelService(CreateEmptyService());

        var exception = await Assert.ThrowsAsync<RpcException>(
            () => service.Execute(
                CreateRequest(payload: "{oops"),
                TestCallContext.Create("tenant-a")));

        Assert.Equal(StatusCode.InvalidArgument, exception.StatusCode);
    }

    [Fact]
    public async Task Execute_PropagatesTenantResolverRpcException()
    {
        var service = new GrpcChannelService(CreateEmptyService());

        var exception = await Assert.ThrowsAsync<RpcException>(
            () => service.Execute(
                CreateRequest(),
                TestCallContext.WithoutCredentials()));

        Assert.Equal(StatusCode.Unauthenticated, exception.StatusCode);
    }

    [Fact]
    public async Task ExecuteStream_StreamingDisabled_MapsToFailedPrecondition()
    {
        var service = new GrpcChannelService(CreateEmptyService(options => options.EnableStreaming = false));

        var exception = await Assert.ThrowsAsync<RpcException>(
            () => service.ExecuteStream(
                CreateRequest(),
                new RecordingServerStreamWriter<GrpcStreamEvent>(),
                TestCallContext.Create("tenant-a")));

        Assert.Equal(StatusCode.FailedPrecondition, exception.StatusCode);
    }

    [Fact]
    public async Task ExecuteStream_WritesEventSequenceToStream()
    {
        var runtime = new FakeAgentRuntime(request => FakeAgentRuntime.Sequence(
            FakeAgentRuntime.OutputDelta("ping ", RunId),
            FakeAgentRuntime.Completed(RunId)));
        var service = new GrpcChannelService(CreateService(runtime));
        var writer = new RecordingServerStreamWriter<GrpcStreamEvent>();

        await service.ExecuteStream(
            CreateRequest(correlationId: "corr-1"),
            writer,
            TestCallContext.Create("tenant-a"));

        Assert.Equal(4, writer.Messages.Count);
        Assert.Equal(GrpcStreamEvent.EventOneofCase.Meta, writer.Messages[0].EventCase);
        Assert.Equal("corr-1", writer.Messages[0].Meta.CorrelationId);
        Assert.Equal(GrpcStreamEvent.EventOneofCase.OutputDelta, writer.Messages[1].EventCase);
        Assert.Equal(GrpcStreamEvent.EventOneofCase.None, writer.Messages[2].EventCase);
        Assert.Equal("RunCompleted", writer.Messages[2].AgentEvent.Type);
        Assert.Equal(GrpcStreamEvent.EventOneofCase.Result, writer.Messages[3].EventCase);
        Assert.Equal("ping ", writer.Messages[3].Result.Output);
    }

    [Fact]
    public async Task ListEndpoints_WithoutToken_ReturnsUnauthenticated()
    {
        var service = new GrpcChannelService(CreateEmptyService());

        var exception = await Assert.ThrowsAsync<RpcException>(
            () => service.ListEndpoints(new GrpcListEndpointsRequest(), TestCallContext.WithoutCredentials()));

        Assert.Equal(StatusCode.Unauthenticated, exception.StatusCode);
    }

    [Fact]
    public async Task GetEndpointMetadata_WithoutToken_ReturnsUnauthenticated()
    {
        var service = new GrpcChannelService(CreateEmptyService());

        var exception = await Assert.ThrowsAsync<RpcException>(
            () => service.GetEndpointMetadata(
                new GrpcEndpointMetadataRequest { EndpointName = "ExecuteAgent" },
                TestCallContext.WithoutCredentials()));

        Assert.Equal(StatusCode.Unauthenticated, exception.StatusCode);
    }

    [Fact]
    public async Task ListEndpoints_ReturnsEndpoints()
    {
        var service = new GrpcChannelService(CreateEmptyService());

        var response = await service.ListEndpoints(new GrpcListEndpointsRequest(), TestCallContext.Create("tenant-a"));

        Assert.Equal("ExecuteAgent", Assert.Single(response.Endpoints).Name);
    }

    [Fact]
    public async Task GetEndpointMetadata_MissingEndpoint_MapsToNotFound()
    {
        var service = new GrpcChannelService(CreateEmptyService());

        var exception = await Assert.ThrowsAsync<RpcException>(
            () => service.GetEndpointMetadata(
                new GrpcEndpointMetadataRequest { EndpointName = "Missing" },
                TestCallContext.Create("tenant-a")));

        Assert.Equal(StatusCode.NotFound, exception.StatusCode);
    }

    [Fact]
    public async Task Execute_CompletesSuccessfully()
    {
        var runtime = new FakeAgentRuntime(request => FakeAgentRuntime.Sequence(
            FakeAgentRuntime.OutputDelta("done", RunId),
            FakeAgentRuntime.Completed(RunId)));
        var service = new GrpcChannelService(CreateService(runtime));

        var response = await service.Execute(
            CreateRequest(), TestCallContext.Create("tenant-a"));

        Assert.Equal("Completed", response.Status);
        Assert.Equal("done", response.Output);
    }

    private static GrpcChannelApplicationService CreateEmptyService(
        Action<GrpcChannelOptions>? configureOptions = null)
        => CreateService(
            new FakeAgentRuntime(request => FakeAgentRuntime.Sequence()),
            configureOptions);

    private static GrpcChannelApplicationService CreateService(
        FakeAgentRuntime runtime,
        Action<GrpcChannelOptions>? configureOptions = null)
    {
        var options = new GrpcChannelOptions();
        configureOptions?.Invoke(options);

        var executor = new DefaultGrpcRuntimeExecutor(runtime);
        var endpoint = new ExecuteAgentEndpoint(executor);
        var registry = new GrpcEndpointRegistry([endpoint]);

        return new GrpcChannelApplicationService(
            registry, new ServiceTokenTenantResolver(TestCallContext.Options), options);
    }

    private static GrpcExecuteRequest CreateRequest(
        string payload = AgentPayload,
        string? endpointName = "ExecuteAgent",
        string conversationKey = "conv-1",
        string? correlationId = null)
        => new()
        {
            EndpointName = endpointName,
            ConversationKey = conversationKey,
            CorrelationId = correlationId ?? string.Empty,
            Payload = payload,
        };
}
