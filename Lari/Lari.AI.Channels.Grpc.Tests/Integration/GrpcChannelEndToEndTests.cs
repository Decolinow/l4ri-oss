using Grpc.Core;
using Grpc.Net.Client;
using Lari.AI.Channels.Grpc.Protos;
using GrpcChannelConnection = Grpc.Net.Client.GrpcChannel;
using Lari.AI.Channels.Grpc.Tests.Infrastructure;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Runs.Domain;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Channels.Grpc.Tests.Integration;

public sealed class GrpcChannelEndToEndTests : IAsyncLifetime
{
    private const string AuthorizationHeader = "authorization";
    private static readonly AgentRunId RunId = new(Guid.Parse("0a0b0c0d-0e0f-1a1b-1c1d-1e1f20212224"));
    private static readonly Guid AgentGuid = Guid.Parse("0a0b0c0d-0e0f-1a1b-1c1d-1e1f20212223");

    private WebApplication _app = null!;
    private GrpcChannelConnection _channel = null!;
    private Protos.GrpcChannel.GrpcChannelClient _client = null!;

    public async ValueTask InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();

        builder.Services.AddSingleton<IAgentRuntime>(new FakeAgentRuntime(request => FakeAgentRuntime.Sequence(
            FakeAgentRuntime.OutputDelta("Hello ", RunId),
            FakeAgentRuntime.OutputDelta("from gRPC", RunId),
            FakeAgentRuntime.Completed(RunId))));

        builder.Configuration.AddInMemoryCollection(EnabledGrpcConfiguration());
        builder.Services.AddGrpcChannel(builder.Configuration);

        _app = builder.Build();
        _app.MapGrpcChannel();
        await _app.StartAsync();

        var testServer = _app.GetTestServer();
        _channel = GrpcChannelConnection.ForAddress("http://localhost", new GrpcChannelOptions
        {
            HttpHandler = testServer.CreateHandler()
        });
        _client = new Protos.GrpcChannel.GrpcChannelClient(_channel);
    }

    public async ValueTask DisposeAsync()
    {
        _channel?.Dispose();
        await _app.DisposeAsync();
    }

    [Fact]
    public async Task Execute_RunsAgentOverRealGrpcTransport()
    {
        var response = await _client.ExecuteAsync(
            CreateExecuteRequest(),
            CreateMetadata("tenant-a"),
            cancellationToken: TestContext.Current.CancellationToken).ResponseAsync;

        Assert.Equal("Completed", response.Status);
        Assert.Equal("Hello from gRPC", response.Output);
        Assert.Equal(RunId.Value.ToString(), response.RunId);
        Assert.Equal("conv-e2e", response.ConversationKey);
        Assert.False(string.IsNullOrWhiteSpace(response.CorrelationId));
    }

    [Fact]
    public async Task Execute_MissingToken_ReturnsUnauthenticated()
    {
        var exception = await Assert.ThrowsAsync<RpcException>(async () =>
            await _client.ExecuteAsync(
                CreateExecuteRequest(),
                cancellationToken: TestContext.Current.CancellationToken).ResponseAsync);

        Assert.Equal(StatusCode.Unauthenticated, exception.StatusCode);
    }

    [Fact]
    public async Task Execute_TenantHeaderWithoutToken_ReturnsUnauthenticated()
    {
        var exception = await Assert.ThrowsAsync<RpcException>(async () =>
            await _client.ExecuteAsync(
                CreateExecuteRequest(),
                new Metadata { { "lari-tenant-id", "tenant-a" } },
                cancellationToken: TestContext.Current.CancellationToken).ResponseAsync);

        Assert.Equal(StatusCode.Unauthenticated, exception.StatusCode);
    }

    [Fact]
    public async Task Execute_UnknownToken_ReturnsUnauthenticated()
    {
        var exception = await Assert.ThrowsAsync<RpcException>(async () =>
            await _client.ExecuteAsync(
                CreateExecuteRequest(),
                new Metadata { { "authorization", "Bearer not-a-configured-token" } },
                cancellationToken: TestContext.Current.CancellationToken).ResponseAsync);

        Assert.Equal(StatusCode.Unauthenticated, exception.StatusCode);
    }

    [Fact]
    public async Task ListEndpoints_WithoutToken_ReturnsUnauthenticated()
    {
        var exception = await Assert.ThrowsAsync<RpcException>(async () =>
            await _client.ListEndpointsAsync(
                new GrpcListEndpointsRequest(),
                cancellationToken: TestContext.Current.CancellationToken).ResponseAsync);

        Assert.Equal(StatusCode.Unauthenticated, exception.StatusCode);
    }

    [Fact]
    public async Task ChannelDisabledByDefault_EndpointIsNotMapped()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton<IAgentRuntime>(new FakeAgentRuntime(request => FakeAgentRuntime.Sequence(
            FakeAgentRuntime.Completed(RunId))));
        builder.Services.AddGrpcChannel(builder.Configuration);

        await using var app = builder.Build();
        app.MapGrpcChannel();
        await app.StartAsync(TestContext.Current.CancellationToken);

        using var channel = GrpcChannelConnection.ForAddress("http://localhost", new GrpcChannelOptions
        {
            HttpHandler = app.GetTestServer().CreateHandler()
        });
        var client = new Protos.GrpcChannel.GrpcChannelClient(channel);

        var exception = await Assert.ThrowsAsync<RpcException>(async () =>
            await client.ListEndpointsAsync(
                new GrpcListEndpointsRequest(),
                cancellationToken: TestContext.Current.CancellationToken).ResponseAsync);

        Assert.Equal(StatusCode.Unimplemented, exception.StatusCode);
    }

    [Fact]
    public async Task Execute_MissingEndpoint_ReturnsNotFound()
    {
        var request = CreateExecuteRequest();
        request.EndpointName = "Missing";

        var exception = await Assert.ThrowsAsync<RpcException>(async () =>
            await _client.ExecuteAsync(
                request,
                CreateMetadata("tenant-a"),
                cancellationToken: TestContext.Current.CancellationToken).ResponseAsync);

        Assert.Equal(StatusCode.NotFound, exception.StatusCode);
    }

    [Fact]
    public async Task ExecuteStream_StreamsMetaDeltasAndResult()
    {
        using var call = _client.ExecuteStream(
            CreateExecuteRequest(correlationId: "corr-e2e"),
            CreateMetadata("tenant-a"),
            cancellationToken: TestContext.Current.CancellationToken);

        var events = new List<GrpcStreamEvent>();
        await foreach (var @event in call.ResponseStream.ReadAllAsync(TestContext.Current.CancellationToken))
        {
            events.Add(@event);
        }

        Assert.Equal(5, events.Count);
        Assert.Equal(GrpcStreamEvent.EventOneofCase.Meta, events[0].EventCase);
        Assert.Equal("corr-e2e", events[0].Meta.CorrelationId);
        Assert.Equal(RunId.Value.ToString(), events[0].Meta.RunId);

        Assert.Equal(GrpcStreamEvent.EventOneofCase.OutputDelta, events[1].EventCase);
        Assert.Equal("Hello ", events[1].OutputDelta.Text);
        Assert.Equal(GrpcStreamEvent.EventOneofCase.OutputDelta, events[2].EventCase);
        Assert.Equal("from gRPC", events[2].OutputDelta.Text);

        Assert.Equal(GrpcStreamEvent.EventOneofCase.None, events[3].EventCase);
        Assert.Equal("RunCompleted", events[3].AgentEvent.Type);
        Assert.Equal(GrpcStreamEvent.EventOneofCase.Result, events[4].EventCase);
        Assert.Equal("Hello from gRPC", events[4].Result.Output);
        Assert.Equal("Completed", events[4].Result.Status);
        Assert.Equal(RunId.Value.ToString(), events[4].Result.RunId);
    }

    [Fact]
    public async Task ListEndpoints_ReturnsRegisteredEndpoint()
    {
        var response = await _client.ListEndpointsAsync(
            new GrpcListEndpointsRequest(),
            CreateMetadata("tenant-a"),
            cancellationToken: TestContext.Current.CancellationToken).ResponseAsync;

        Assert.Equal("ExecuteAgent", Assert.Single(response.Endpoints).Name);
    }

    [Fact]
    public async Task Execute_OversizedMessage_RejectedAtTransportLevel()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Modules:grpc:MaxReceiveMessageSize"] = "1024"
        });
        builder.Services.AddSingleton<IAgentRuntime>(new FakeAgentRuntime(request => FakeAgentRuntime.Sequence(
            FakeAgentRuntime.Completed(RunId))));
        builder.Configuration.AddInMemoryCollection(EnabledGrpcConfiguration());
        builder.Services.AddGrpcChannel(builder.Configuration);

        await using var app = builder.Build();
        app.MapGrpcChannel();
        await app.StartAsync(TestContext.Current.CancellationToken);

        using var channel = GrpcChannelConnection.ForAddress("http://localhost", new GrpcChannelOptions
        {
            HttpHandler = app.GetTestServer().CreateHandler()
        });
        var client = new Protos.GrpcChannel.GrpcChannelClient(channel);

        var request = CreateExecuteRequest();
        request.Payload = "{" + new string('x', 4096) + "}";

        var exception = await Assert.ThrowsAsync<RpcException>(async () =>
            await client.ExecuteAsync(
                request,
                CreateMetadata("tenant-a"),
                cancellationToken: TestContext.Current.CancellationToken).ResponseAsync);

        Assert.Equal(StatusCode.ResourceExhausted, exception.StatusCode);
    }

    private static GrpcExecuteRequest CreateExecuteRequest(string? correlationId = null)
        => new()
        {
            EndpointName = "ExecuteAgent",
            ConversationKey = "conv-e2e",
            CorrelationId = correlationId ?? string.Empty,
            Payload = $"{{\"agentId\":\"{AgentGuid}\",\"input\":\"Hello\"}}",
        };

    private static Dictionary<string, string?> EnabledGrpcConfiguration()
        => new()
        {
            ["Modules:grpc:Enabled"] = "true",
            ["Modules:grpc:ServiceTokens:0:TenantId"] = TestCallContext.TenantAId,
            ["Modules:grpc:ServiceTokens:0:Token"] = TestCallContext.TokenFor(TestCallContext.TenantAId),
            ["Modules:grpc:ServiceTokens:1:TenantId"] = TestCallContext.TenantBId,
            ["Modules:grpc:ServiceTokens:1:Token"] = TestCallContext.TokenFor(TestCallContext.TenantBId),
        };

    private static Metadata CreateMetadata(string tenantId)
        => new() { { AuthorizationHeader, $"Bearer {TestCallContext.TokenFor(tenantId)}" } };
}
