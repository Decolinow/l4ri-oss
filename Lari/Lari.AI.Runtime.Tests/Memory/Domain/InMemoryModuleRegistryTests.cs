using Lari.AI.Core.Modules.Domain;
using Lari.AI.Runtime.Modules.Infrastructure.InMemory;
using Xunit;

namespace Lari.AI.Runtime.Tests.Memory.Domain;

public class InMemoryModuleRegistryTests
{
    [Fact]
    public void ListRegistered_ReturnsEveryDescriptor()
    {
        var registry = new InMemoryModuleRegistry(
        [
            new ModuleDescriptor("qdrant", ModuleCategory.VectorStorage, "Qdrant"),
            new ModuleDescriptor("openrouter", ModuleCategory.ModelProvider, "OpenRouter"),
        ]);

        var modules = registry.ListRegistered();

        Assert.Equal(2, modules.Count);
        Assert.Contains(modules, module => module.Name == "qdrant");
        Assert.Contains(modules, module => module.Name == "openrouter");
    }

    [Fact]
    public void ListRegistered_WhenTheSameNameIsRegisteredMultipleTimes_KeepsOnlyOneEntry()
    {
        // Mirrors the real case: all four AddLariRedisXxx methods each add a
        // "redis" descriptor, since any of them can be called independently.
        var registry = new InMemoryModuleRegistry(
        [
            new ModuleDescriptor("redis", ModuleCategory.Cache, "Redis"),
            new ModuleDescriptor("redis", ModuleCategory.Cache, "Redis"),
            new ModuleDescriptor("redis", ModuleCategory.Cache, "Redis"),
        ]);

        var modules = registry.ListRegistered();

        Assert.Single(modules);
    }

    [Fact]
    public void ListRegistered_IsCaseInsensitiveByName()
    {
        var registry = new InMemoryModuleRegistry(
        [
            new ModuleDescriptor("MongoDB", ModuleCategory.Persistence, "MongoDB"),
            new ModuleDescriptor("mongodb", ModuleCategory.Persistence, "MongoDB"),
        ]);

        var modules = registry.ListRegistered();

        Assert.Single(modules);
    }

    [Fact]
    public void ListRegistered_SupportsChannelModules()
    {
        var registry = new InMemoryModuleRegistry(
        [
            new ModuleDescriptor("whatsapp", ModuleCategory.Channels, "WhatsApp"),
            new ModuleDescriptor("grpc", ModuleCategory.Channels, "gRPC"),
        ]);

        var modules = registry.ListRegistered();

        Assert.Equal(2, modules.Count);
        Assert.All(modules, module => Assert.Equal(ModuleCategory.Channels, module.Category));
        Assert.Contains(modules, module => module.Name == "whatsapp");
        Assert.Contains(modules, module => module.Name == "grpc");
    }

    [Fact]
    public void ListRegistered_KeepsSocialModulesInTheirOwnCategory()
    {
        var registry = new InMemoryModuleRegistry(
        [
            new ModuleDescriptor("whatsapp", ModuleCategory.Channels, "WhatsApp"),
            new ModuleDescriptor("meta", ModuleCategory.Social, "Facebook Page"),
        ]);

        var modules = registry.ListRegistered();

        Assert.Equal(ModuleCategory.Channels, modules.Single(module => module.Name == "whatsapp").Category);
        Assert.Equal(ModuleCategory.Social, modules.Single(module => module.Name == "meta").Category);
    }
}
