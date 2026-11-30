using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Core.Prompts.Ports;
using Lari.AI.Runtime.Prompts.Application;
using Lari.AI.Runtime.Prompts.Infrastructure.InMemory;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Runtime.Tests.Prompts;

public sealed class PromptCatalogTests
{
    [Fact]
    public async Task InMemoryPromptCatalog_TenantOverrideWinsOverSharedDefault()
    {
        var catalog = new InMemoryPromptCatalog(
        [
            new() { Key = "research.policy", Content = "shared", OwnerModule = "research" },
            new() { Key = "research.policy", Content = "tenant", OwnerModule = "research", TenantId = "tenant-a" }
        ]);

        Assert.Equal(
            "shared",
            (await catalog.GetAsync("research.policy", "tenant-b", TestContext.Current.CancellationToken))!.Content);
        Assert.Equal(
            "tenant",
            (await catalog.GetAsync("research.policy", "tenant-a", TestContext.Current.CancellationToken))!.Content);
    }

    [Fact]
    public async Task AddPrompts_RegistersModuleAndSeedsDefaultsIdempotently()
    {
        var services = new ServiceCollection();
        services.AddPrompts();
        using var provider = services.BuildServiceProvider();

        var descriptor = provider.GetServices<ModuleDescriptor>().Single(d => d.Name == "prompts");
        Assert.Equal(ModuleCategory.Prompts, descriptor.Category);

        var handler = provider.GetServices<IModuleActivationHandler>()
            .Single(handler => handler.ModuleName == "prompts");
        await handler.OnEnabledAsync("tenant-a", TestContext.Current.CancellationToken);
        await handler.OnEnabledAsync("tenant-a", TestContext.Current.CancellationToken);

        var prompts = await provider.GetRequiredService<IPromptCatalog>()
            .ListAsync("tenant-a", cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(4, prompts.Count);
        Assert.Contains(prompts, prompt => prompt.Key == "prompts.evidence-grounding");
    }
}
