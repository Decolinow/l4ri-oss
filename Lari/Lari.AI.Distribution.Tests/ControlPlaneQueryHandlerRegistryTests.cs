using Lari.AI.Distribution.Application;
using Lari.AI.Distribution.Contracts;
using Lari.AI.Distribution.Ports;
using Xunit;

namespace Lari.AI.Distribution.Tests;

public sealed class ControlPlaneQueryHandlerRegistryTests
{
    [Fact]
    public void Register_then_TryGet_resolves_the_same_handler()
    {
        var registry = new ControlPlaneQueryHandlerRegistry();
        var handler = new FakeHandler("retrieval");

        registry.Register(handler);

        Assert.True(registry.TryGet("retrieval", out var resolved));
        Assert.Same(handler, resolved);
    }

    [Fact]
    public void TryGet_returns_false_for_an_unregistered_capability()
    {
        var registry = new ControlPlaneQueryHandlerRegistry();

        Assert.False(registry.TryGet("memory", out _));
    }

    [Fact]
    public void Register_throws_on_a_duplicate_capability_name()
    {
        var registry = new ControlPlaneQueryHandlerRegistry();
        registry.Register(new FakeHandler("retrieval"));

        var ex = Assert.Throws<DistributionException>(() => registry.Register(new FakeHandler("retrieval")));
        Assert.Equal(DistributionErrorCode.InvalidRequest, ex.ErrorCode);
    }

    private sealed class FakeHandler(string capability) : IControlPlaneQueryHandler
    {
        public string Capability { get; } = capability;

        public Task<ControlPlaneQueryResponse> HandleAsync(
            ControlPlaneQueryRequest request, CancellationToken cancellationToken = default)
            => Task.FromResult(ControlPlaneQueryResponse.Ok(ReadOnlyMemory<byte>.Empty));
    }
}
