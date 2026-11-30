using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.Modules.Application;
using Lari.AI.Runtime.Modules.Infrastructure.InMemory;
using Lari.AI.Runtime.Tools.Infrastructure.InMemory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.Modules.Domain;

public sealed class ModuleToolRegistrarTests
{
    private sealed class TestTool
    {
        [LariTool("test_tool")]
        public string Execute(string input) => input;
    }

    [Fact]
    public async Task RegisterAllAsync_RegistersToolsWithCorrectOwnerModule()
    {
        var provider = new Mock<IModuleToolProvider>();
        provider.Setup(p => p.ModuleName).Returns("test-module");
        provider.Setup(p => p.GetTools(It.IsAny<IServiceProvider>()))
            .Returns([new TestTool()]);

        var services = new ServiceCollection();
        services.AddSingleton(provider.Object);
        services.AddSingleton<InMemoryToolRegistry>();

        var sp = services.BuildServiceProvider();

        var registrar = new ModuleToolRegistrar(sp, NullLogger<ModuleToolRegistrar>.Instance);
        await registrar.RegisterAllAsync(cancellationToken: TestContext.Current.CancellationToken);

        var registry = sp.GetRequiredService<InMemoryToolRegistry>();
        var descriptor = await registry.GetDescriptorAsync("test_tool", cancellationToken: TestContext.Current.CancellationToken);

        Assert.NotNull(descriptor);
        Assert.Equal("test-module", descriptor!.OwnerModule);
    }

    private sealed class TestToolA
    {
        [LariTool("test_tool_a")]
        public string Execute(string input) => input;
    }

    private sealed class TestToolB
    {
        [LariTool("test_tool_b")]
        public string Execute(string input) => input;
    }

    [Fact]
    public async Task RegisterAllAsync_WithMultipleProviders_RegistersAllTools()
    {
        var provider1 = new Mock<IModuleToolProvider>();
        provider1.Setup(p => p.ModuleName).Returns("module-a");
        provider1.Setup(p => p.GetTools(It.IsAny<IServiceProvider>()))
            .Returns([new TestToolA()]);

        var provider2 = new Mock<IModuleToolProvider>();
        provider2.Setup(p => p.ModuleName).Returns("module-b");
        provider2.Setup(p => p.GetTools(It.IsAny<IServiceProvider>()))
            .Returns([new TestToolB()]);

        var services = new ServiceCollection();
        services.AddSingleton(provider1.Object);
        services.AddSingleton(provider2.Object);
        services.AddSingleton<InMemoryToolRegistry>();

        var sp = services.BuildServiceProvider();

        var registrar = new ModuleToolRegistrar(sp, NullLogger<ModuleToolRegistrar>.Instance);
        await registrar.RegisterAllAsync(cancellationToken: TestContext.Current.CancellationToken);

        var registry = sp.GetRequiredService<InMemoryToolRegistry>();
        var allTools = registry.ListAll();

        Assert.Equal(2, allTools.Count);
        Assert.Contains(allTools, t => t.Name == "test_tool_a" && t.OwnerModule == "module-a");
        Assert.Contains(allTools, t => t.Name == "test_tool_b" && t.OwnerModule == "module-b");
    }

    [Fact]
    public async Task RegisterAllAsync_WithEmptyProvider_DoesNotRegisterTools()
    {
        var provider = new Mock<IModuleToolProvider>();
        provider.Setup(p => p.ModuleName).Returns("empty-module");
        provider.Setup(p => p.GetTools(It.IsAny<IServiceProvider>()))
            .Returns([]);

        var services = new ServiceCollection();
        services.AddSingleton(provider.Object);
        services.AddSingleton<InMemoryToolRegistry>();

        var sp = services.BuildServiceProvider();

        var registrar = new ModuleToolRegistrar(sp, NullLogger<ModuleToolRegistrar>.Instance);
        await registrar.RegisterAllAsync(cancellationToken: TestContext.Current.CancellationToken);

        var registry = sp.GetRequiredService<InMemoryToolRegistry>();
        Assert.Empty(registry.ListAll());
    }

    [Fact]
    public async Task RegisterAllAsync_WithNoProviders_DoesNotThrow()
    {
        var services = new ServiceCollection();
        services.AddSingleton<InMemoryToolRegistry>();

        var sp = services.BuildServiceProvider();

        var registrar = new ModuleToolRegistrar(sp, NullLogger<ModuleToolRegistrar>.Instance);
        await registrar.RegisterAllAsync(cancellationToken: TestContext.Current.CancellationToken);

        var registry = sp.GetRequiredService<InMemoryToolRegistry>();
        Assert.Empty(registry.ListAll());
    }

    [Fact]
    public async Task RegisterAllAsync_WithVectorStorageModule_RegistersRuntimeOwnedRagTools()
    {
        var services = new ServiceCollection();
        services.AddSingleton<InMemoryToolRegistry>();
        services.AddSingleton(Mock.Of<IRagManagementService>());
        services.AddSingleton(new ModuleDescriptor(
            "test-vector",
            ModuleCategory.VectorStorage,
            "Test Vector Store"));

        var sp = services.BuildServiceProvider();
        var registrar = new ModuleToolRegistrar(
            sp,
            NullLogger<ModuleToolRegistrar>.Instance);

        await registrar.RegisterAllAsync(
            cancellationToken: TestContext.Current.CancellationToken);

        var tools = sp.GetRequiredService<InMemoryToolRegistry>().ListAll();
        Assert.Contains(
            tools,
            tool => tool.Name == "search_knowledge_base"
                    && tool.OwnerModule is null);
        Assert.Contains(
            tools,
            tool => tool.Name == "search_document"
                    && tool.OwnerModule is null);
    }

    [Fact]
    public async Task RegisterAllAsync_WithMultipleVectorStorageModules_KeepsRagToolsVisibleWhenOneIsEnabled()
    {
        var services = new ServiceCollection();
        services.AddSingleton<InMemoryToolRegistry>();
        services.AddSingleton(Mock.Of<IRagManagementService>());
        services.AddSingleton(new ModuleDescriptor(
            "qdrant",
            ModuleCategory.VectorStorage,
            "Qdrant"));
        services.AddSingleton(new ModuleDescriptor(
            "in-memory-vector",
            ModuleCategory.VectorStorage,
            "In-Memory Vector Store"));

        var sp = services.BuildServiceProvider();
        await new ModuleToolRegistrar(
                sp,
                NullLogger<ModuleToolRegistrar>.Instance)
            .RegisterAllAsync(TestContext.Current.CancellationToken);

        var enablement = new InMemoryModuleEnablementStore();
        await enablement.UpsertAsync(
            new ModuleEnablementRecord(
                "tenant-a",
                "qdrant",
                true,
                DateTimeOffset.UtcNow,
                "test"),
            TestContext.Current.CancellationToken);
        var registry = new ModuleGatedToolRegistry(
            sp.GetRequiredService<InMemoryToolRegistry>(),
            enablement);

        var descriptor = await registry.GetDescriptorAsync(
            "search_knowledge_base",
            "tenant-a",
            TestContext.Current.CancellationToken);

        Assert.NotNull(descriptor);
        Assert.Null(descriptor!.OwnerModule);
    }

    [Fact]
    public void AddModuleToolRegistrar_RegistersSingleton()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddModuleToolRegistrar();

        var sp = services.BuildServiceProvider();
        var registrar = sp.GetService<ModuleToolRegistrar>();

        Assert.NotNull(registrar);
    }

    [Fact]
    public void EmptyModuleToolProvider_ReturnsNoTools()
    {
        var provider = new EmptyModuleToolProvider("test");
        Assert.Equal("test", provider.ModuleName);
        Assert.Empty(provider.GetTools(Mock.Of<IServiceProvider>()));
    }
}
