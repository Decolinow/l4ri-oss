using Lari.AI.Channels.Grpc.Contracts;
using Lari.AI.Channels.Grpc.Endpoints;
using Lari.AI.Core.Runs.Domain;
using Xunit;

namespace Lari.AI.Channels.Grpc.Tests.Endpoints;

public sealed class GrpcEndpointRegistryTests
{
    [Fact]
    public void Register_AddsEndpointForLookup()
    {
        var registry = new GrpcEndpointRegistry();
        var endpoint = new StubEndpoint("Alpha", supportsStreaming: false);

        registry.Register(endpoint);

        Assert.True(registry.TryGet("Alpha", out var resolved));
        Assert.Same(endpoint, resolved);
    }

    [Fact]
    public void TryGet_IsCaseInsensitive()
    {
        var registry = new GrpcEndpointRegistry();
        registry.Register(new StubEndpoint("ExecuteAgent", supportsStreaming: true));

        Assert.True(registry.TryGet("executeagent", out _));
        Assert.True(registry.TryGet("EXECUTEAGENT", out _));
    }

    [Fact]
    public void TryGet_MissingEndpoint_ReturnsFalse()
    {
        var registry = new GrpcEndpointRegistry();

        Assert.False(registry.TryGet("Missing", out _));
    }

    [Fact]
    public void Register_DuplicateName_Throws()
    {
        var registry = new GrpcEndpointRegistry();
        registry.Register(new StubEndpoint("Same", supportsStreaming: false));

        var exception = Assert.Throws<InvalidOperationException>(
            () => registry.Register(new StubEndpoint("Same", supportsStreaming: false)));

        Assert.Contains("already registered", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Register_EmptyName_Throws()
    {
        var registry = new GrpcEndpointRegistry();

        Assert.Throws<ArgumentException>(
            () => registry.Register(new StubEndpoint(string.Empty, supportsStreaming: false)));
    }

    [Fact]
    public void List_ReturnsRegisteredEndpointsOrderedByName()
    {
        var registry = new GrpcEndpointRegistry();
        registry.Register(new StubEndpoint("Zeta", supportsStreaming: false));
        registry.Register(new StubEndpoint("Alpha", supportsStreaming: true));

        var endpoints = registry.List();

        Assert.Equal(["Alpha", "Zeta"], endpoints.Select(endpoint => endpoint.Name));
    }

    [Fact]
    public void Constructor_RegistersDiscoveredEndpoints()
    {
        var endpoint = new StubEndpoint("Discovered", supportsStreaming: true);
        var registry = new GrpcEndpointRegistry([endpoint]);

        Assert.True(registry.TryGet("Discovered", out var resolved));
        Assert.Same(endpoint, resolved);
    }

    [Fact]
    public void Register_RejectsNull()
    {
        var registry = new GrpcEndpointRegistry();

        Assert.Throws<ArgumentNullException>(() => registry.Register(null!));
    }

    private sealed class StubEndpoint(string name, bool supportsStreaming) : IGrpcAgentExecutionEndpoint
    {
        public string Name { get; } = name;
        public string? Description => "Test endpoint";
        public bool SupportsStreaming { get; } = supportsStreaming;

        public ValueTask<GrpcEndpointExecutionPlan> BuildPlanAsync(
            GrpcEndpointExecutionContext context,
            CancellationToken cancellationToken)
            => throw new NotSupportedException();

        public IAsyncEnumerable<AgentRunEvent> ExecuteAsync(
            GrpcEndpointExecutionPlan plan,
            CancellationToken cancellationToken)
            => throw new NotSupportedException();
    }
}
