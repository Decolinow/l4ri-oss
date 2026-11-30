using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Skills.Domain;
using Lari.AI.Core.Skills.Ports;
using Lari.AI.Runtime.Skills.Infrastructure.InMemory;
using Lari.AI.Runtime.Skills.Application;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Runtime.Tests.Skills;

public sealed class SkillCatalogTests
{
    private static SkillDefinition Skill(string key, string content, string tenantId = "", string ownerModule = "skills") => new()
    {
        Key = key,
        Description = content,
        Instructions = content,
        TenantId = tenantId,
        OwnerModule = ownerModule,
    };

    [Fact]
    public async Task InMemorySkillCatalog_TenantOverrideWinsOverSharedDefault()
    {
        var catalog = new InMemorySkillCatalog(
        [
            Skill("finance.reconcile", "shared"),
            Skill("finance.reconcile", "tenant", tenantId: "tenant-a")
        ]);

        Assert.Equal(
            "shared",
            (await catalog.GetAsync("finance.reconcile", "tenant-b", TestContext.Current.CancellationToken))!.Description);
        Assert.Equal(
            "tenant",
            (await catalog.GetAsync("finance.reconcile", "tenant-a", TestContext.Current.CancellationToken))!.Description);
    }

    [Fact]
    public async Task InMemorySkillCatalog_GetAsync_ReturnsNullWhenMissing()
    {
        var catalog = new InMemorySkillCatalog();

        var result = await catalog.GetAsync("missing.key", "tenant-a", TestContext.Current.CancellationToken);

        Assert.Null(result);
    }

    [Fact]
    public async Task InMemorySkillCatalog_ListAsync_MergesSharedAndTenantByKeyFilteredByOwnerModule()
    {
        var catalog = new InMemorySkillCatalog(
        [
            Skill("finance.reconcile", "shared", ownerModule: "finance"),
            Skill("hr.onboard", "shared", ownerModule: "hr"),
            Skill("finance.reconcile", "tenant", tenantId: "tenant-a", ownerModule: "finance")
        ]);

        var listed = await catalog.ListAsync("tenant-a", ownerModule: "finance", cancellationToken: TestContext.Current.CancellationToken);

        var single = Assert.Single(listed);
        Assert.Equal("finance.reconcile", single.Key);
        Assert.Equal("tenant", single.Description);
    }

    [Fact]
    public async Task InMemorySkillCatalog_RemoveAsync_RemovesOnlyTheScopedEntry()
    {
        var catalog = new InMemorySkillCatalog(
        [
            Skill("finance.reconcile", "shared"),
            Skill("finance.reconcile", "tenant", tenantId: "tenant-a")
        ]);

        var removed = await catalog.RemoveAsync("finance.reconcile", "tenant-a", TestContext.Current.CancellationToken);

        Assert.True(removed);
        Assert.Equal(
            "shared",
            (await catalog.GetAsync("finance.reconcile", "tenant-a", TestContext.Current.CancellationToken))!.Description);
    }

    [Fact]
    public void InMemorySkillCatalog_Constructor_RejectsInvalidSeed()
    {
        Assert.Throws<ArgumentException>(() => new InMemorySkillCatalog([Skill("Invalid Key", "x")]));
    }

    [Fact]
    public async Task AddSkills_RegistersModuleDescriptorAndInMemoryCatalog()
    {
        var services = new ServiceCollection();
        services.AddSkills();
        using var provider = services.BuildServiceProvider();

        var descriptor = provider.GetServices<ModuleDescriptor>().Single(d => d.Name == "skills");
        Assert.Equal(ModuleCategory.Skills, descriptor.Category);

        var catalog = provider.GetRequiredService<ISkillCatalog>();
        await catalog.UpsertAsync(Skill("finance.reconcile", "shared"), TestContext.Current.CancellationToken);
        var found = await catalog.GetAsync("finance.reconcile", "tenant-a", TestContext.Current.CancellationToken);
        Assert.NotNull(found);

        Assert.NotNull(provider.GetRequiredService<ISkillActivationStore>());
    }

    [Fact]
    public async Task AddSkills_OverlaysBuiltInsWhenAPersistentCatalogWasRegisteredFirst()
    {
        var services = new ServiceCollection();
        services.AddSingleton<ISkillCatalog>(new InMemorySkillCatalog());
        services.AddSkills();
        using var provider = services.BuildServiceProvider();

        var catalog = provider.GetRequiredService<ISkillCatalog>();
        var builtIn = await catalog.GetAsync(
            "core.workspace-inspection",
            "tenant-a",
            TestContext.Current.CancellationToken);

        Assert.NotNull(builtIn);
        Assert.Contains("read_file", builtIn.AllowedTools);

        await catalog.UpsertAsync(
            Skill("core.workspace-inspection", "tenant override", "tenant-a"),
            TestContext.Current.CancellationToken);
        Assert.Equal(
            "tenant override",
            (await catalog.GetAsync("core.workspace-inspection", "tenant-a", TestContext.Current.CancellationToken))!.Description);
    }
}
