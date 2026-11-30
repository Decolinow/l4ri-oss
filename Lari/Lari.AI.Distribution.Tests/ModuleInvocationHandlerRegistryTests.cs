using Lari.AI.Distribution.Application;
using Lari.AI.Distribution.Contracts;
using Lari.AI.Distribution.Ports;
using Xunit;

namespace Lari.AI.Distribution.Tests;

public sealed class ModuleInvocationHandlerRegistryTests
{
    [Fact]
    public void Register_then_TryGet_resolves_the_same_handler()
    {
        var registry = new ModuleInvocationHandlerRegistry();
        var handler = new FakeHandler("retrieval");

        registry.Register(handler);

        Assert.True(registry.TryGet("retrieval", out var resolved));
        Assert.Same(handler, resolved);
    }

    [Fact]
    public void TryGet_returns_false_for_an_unregistered_capability()
    {
        var registry = new ModuleInvocationHandlerRegistry();

        Assert.False(registry.TryGet("memory", out _));
    }

    [Fact]
    public void Register_throws_on_a_duplicate_capability_name()
    {
        var registry = new ModuleInvocationHandlerRegistry();
        registry.Register(new FakeHandler("retrieval"));

        var ex = Assert.Throws<DistributionException>(() => registry.Register(new FakeHandler("retrieval")));
        Assert.Equal(DistributionErrorCode.InvalidRequest, ex.ErrorCode);
    }

    [Fact]
    public void Capability_lookup_is_case_insensitive()
    {
        var registry = new ModuleInvocationHandlerRegistry();
        registry.Register(new FakeHandler("Retrieval"));

        Assert.True(registry.TryGet("retrieval", out _));
    }

    private sealed class FakeHandler(string capability) : IModuleInvocationHandler
    {
        public string Capability { get; } = capability;

        public Task<ModuleInvocationResponse> HandleAsync(
            ModuleInvocationRequest request, CancellationToken cancellationToken = default)
            => Task.FromResult(ModuleInvocationResponse.Ok(request.CorrelationId, ReadOnlyMemory<byte>.Empty));

        public IAsyncEnumerable<ModuleInvocationChunk> HandleStreamAsync(
            ModuleInvocationRequest request, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }
}
