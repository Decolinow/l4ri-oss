using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Memory.Ports;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Core.Skills.Ports;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Runtime.Agents.Files;
using Lari.AI.Runtime.Tools.Application;
using Lari.AI.Runtime.Tools.Infrastructure.InMemory;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.Tools;

public sealed class CoreAgentToolRegistrationExtensionsTests
{
    [Fact]
    public async Task RegistersGenericToolsWithoutModuleOwnersAndCanBeCalledTwice()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IAgentWorkspaceDirectory>(new LocalAgentWorkspaceDirectory(
            Path.Combine(Path.GetTempPath(), "l4ri-core-tools", Guid.NewGuid().ToString("N"))));
        services.AddSingleton<InMemoryToolRegistry>();
        services.AddSingleton(new HttpClient());
        services.AddSingleton(Mock.Of<IAgentRegistry>());
        services.AddSingleton(Mock.Of<IMemoryService>());
        services.AddSingleton(Mock.Of<IRunStore>());
        services.AddSingleton(Mock.Of<ISkillCatalog>());
        services.AddSingleton(Mock.Of<ISkillActivationStore>());

        using var provider = services.BuildServiceProvider();
        await provider.RegisterLariCoreAgentToolsAsync(TestContext.Current.CancellationToken);
        var registry = provider.GetRequiredService<InMemoryToolRegistry>();
        var first = await registry.ListAsync(
            ToolQuery.All,
            TestContext.Current.CancellationToken);
        await provider.RegisterLariCoreAgentToolsAsync(TestContext.Current.CancellationToken);
        var second = await registry.ListAsync(
            ToolQuery.All,
            TestContext.Current.CancellationToken);

        var expectedNames = new[]
        {
            "delete_file",
            "delete_memory",
            "fetch_url_content",
            "ask_user_question",
            "find_in_file",
            "get_current_datetime",
            "get_environment_variable",
            "get_file_info",
            "get_random_number",
            "get_system_information",
            "generate_guid",
            "grep_search",
            "list_directory",
            "move",
            "read_file",
            "read_skill",
            "replace_text",
            "save_memory",
            "search_memory",
            "search_skills",
            "update_memory",
            "write_file"
        };

        Assert.Equal(expectedNames.OrderBy(name => name), first.Select(tool => tool.Name).OrderBy(name => name));
        Assert.Equal(first.Select(tool => tool.Name).OrderBy(name => name), second.Select(tool => tool.Name).OrderBy(name => name));
        Assert.All(first, tool => Assert.Null(tool.OwnerModule));
    }
}
