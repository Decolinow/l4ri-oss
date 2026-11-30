using Lari.AI.Core.Modules.Domain;
using Moq;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.Modules.Application;
using Lari.AI.Runtime.Modules.Infrastructure.InMemory;
using Xunit;

namespace Lari.AI.Runtime.Tests.Modules.Domain;

/// <summary>
/// Regression coverage for <see cref="ModuleGatedToolRegistry"/>, including
/// the R5.1 gap fixed alongside this test: <c>ListAsync</c> previously had
/// no tenant-scoped overload at all, so a disabled module's tools stayed
/// visible in any listing (admin tool pickers, status endpoints) even
/// though <c>GetDescriptorAsync(name, tenantId, ct)</c> already blocked
/// invoking them.
/// </summary>
public sealed class ModuleGatedToolRegistryTests
{
    [Fact]
    public async Task ListAsync_ForATenant_PassesTheTenantToTheInnerRegistry()
    {
        // The gate used to call the inner registry's unscoped listing, so tenant-owned tools of every
        // tenant reached the caller. The tenant must reach the inner registry.
        var ct = TestContext.Current.CancellationToken;
        var inner = new Mock<IToolRegistry>();
        inner.Setup(registry => registry.ListAsync(It.IsAny<ToolQuery>(), "tenant-b", ct))
            .ReturnsAsync(Array.Empty<ToolDescriptor>());
        var gate = new ModuleGatedToolRegistry(inner.Object, new InMemoryModuleEnablementStore());

        await gate.ListAsync(ToolQuery.All, "tenant-b", ct);

        inner.Verify(registry => registry.ListAsync(It.IsAny<ToolQuery>(), "tenant-b", ct), Times.Once);
        inner.Verify(registry => registry.ListAsync(It.IsAny<ToolQuery>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task GetDescriptorAsync_WithEnabledOwnerModule_ReturnsDescriptor()
    {
        var inner = new FakeToolRegistry([Tool("rag_search", "qdrant")]);
        var enablement = new InMemoryModuleEnablementStore();
        await enablement.UpsertAsync(
            new ModuleEnablementRecord("t1", "qdrant", true, DateTimeOffset.UtcNow, "test"), cancellationToken: TestContext.Current.CancellationToken);
        var registry = new ModuleGatedToolRegistry(inner, enablement);

        var descriptor = await registry.GetDescriptorAsync("rag_search", "t1", cancellationToken: TestContext.Current.CancellationToken);

        Assert.NotNull(descriptor);
    }

    [Fact]
    public async Task GetDescriptorAsync_WithDisabledOwnerModule_ReturnsNull()
    {
        var inner = new FakeToolRegistry([Tool("rag_search", "qdrant")]);
        var enablement = new InMemoryModuleEnablementStore();
        var registry = new ModuleGatedToolRegistry(inner, enablement);

        var descriptor = await registry.GetDescriptorAsync("rag_search", "t1", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Null(descriptor);
    }

    [Fact]
    public async Task GetDescriptorAsync_WithNoOwnerModule_AlwaysReturnsDescriptor()
    {
        var inner = new FakeToolRegistry([Tool("system_info", ownerModule: null)]);
        var enablement = new InMemoryModuleEnablementStore();
        var registry = new ModuleGatedToolRegistry(inner, enablement);

        var descriptor = await registry.GetDescriptorAsync("system_info", "t1", cancellationToken: TestContext.Current.CancellationToken);

        Assert.NotNull(descriptor);
    }

    [Fact]
    public async Task ListAsync_WithTenant_ExcludesToolsOwnedByDisabledModules()
    {
        var inner = new FakeToolRegistry(
        [
            Tool("system_info", ownerModule: null),
            Tool("rag_search", "qdrant"),
            Tool("openrouter_chat", "openrouter")
        ]);
        var enablement = new InMemoryModuleEnablementStore();
        await enablement.UpsertAsync(
            new ModuleEnablementRecord("t1", "qdrant", true, DateTimeOffset.UtcNow, "test"), cancellationToken: TestContext.Current.CancellationToken);
        // "openrouter" left at its default (disabled).
        var registry = new ModuleGatedToolRegistry(inner, enablement);

        var tools = await registry.ListAsync(ToolQuery.All, "t1", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Contains(tools, tool => tool.Name == "system_info");
        Assert.Contains(tools, tool => tool.Name == "rag_search");
        Assert.DoesNotContain(tools, tool => tool.Name == "openrouter_chat");
    }

    [Fact]
    public async Task ListAsync_WithoutTenant_FallsBackToUnfilteredListing()
    {
        var inner = new FakeToolRegistry([Tool("rag_search", "qdrant")]);
        var enablement = new InMemoryModuleEnablementStore();
        var registry = new ModuleGatedToolRegistry(inner, enablement);

        var tools = await registry.ListAsync(ToolQuery.All, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Contains(tools, tool => tool.Name == "rag_search");
    }

    private static ToolDescriptor Tool(string name, string? ownerModule)
        => new(name, $"{name} description", [])
        {
            OwnerModule = ownerModule
        };

    private sealed class FakeToolRegistry(IReadOnlyList<ToolDescriptor> tools) : IToolRegistry
    {
        public ValueTask<IReadOnlyList<ToolDescriptor>> ListAsync(ToolQuery query, string tenantId, CancellationToken cancellationToken = default)
            => ListAsync(query, cancellationToken);

        public ValueTask<IReadOnlyList<ToolDescriptor>> ListAsync(
            ToolQuery query, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(tools);

        public ValueTask<ToolDescriptor?> GetDescriptorAsync(
            string name, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(tools.FirstOrDefault(tool => tool.Name == name));

        public ValueTask<ToolDescriptor?> GetDescriptorAsync(
            string name, string tenantId, CancellationToken cancellationToken = default)
            => GetDescriptorAsync(name, cancellationToken);
    }
}
