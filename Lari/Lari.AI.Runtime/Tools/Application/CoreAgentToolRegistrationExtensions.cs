using Lari.AI.Core.Conversations.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Memory.Ports;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Core.Skills.Ports;
using Lari.AI.Runtime.Agents.Files;
using Lari.AI.Runtime.BackgroundActions;
using Lari.AI.Runtime.Memory.Application;
using Lari.AI.Runtime.Modules.Application;
using Lari.AI.Runtime.Tools.BuiltIn;
using Lari.AI.Runtime.Tools.Infrastructure.InMemory;
using Microsoft.Extensions.DependencyInjection;

namespace Lari.AI.Runtime.Tools.Application;

/// <summary>Registers the generic built-in tools owned by the community Runtime.</summary>
public static class CoreAgentToolRegistrationExtensions
{
    /// <summary>
    /// Adds the filesystem, system, network, memory, and skills tools to the host's
    /// in-memory tool registry. Call this after building the service provider and before
    /// registering edition-specific tools or running <see cref="ModuleToolRegistrar"/>.
    /// </summary>
    public static async Task RegisterLariCoreAgentToolsAsync(
        this IServiceProvider serviceProvider,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(serviceProvider);

        var registry = serviceProvider.GetRequiredService<InMemoryToolRegistry>();
        var workspace = serviceProvider.GetRequiredService<IAgentWorkspaceDirectory>();

        await registry.RegisterAsync(
            new FileSystemTools(workspace.RootDirectory, workspace),
            cancellationToken: cancellationToken).ConfigureAwait(false);
        await registry.RegisterAsync(
            new SystemTools(),
            cancellationToken: cancellationToken).ConfigureAwait(false);
        await registry.RegisterAsync(
            new NetworkTools(serviceProvider.GetRequiredService<HttpClient>()),
            cancellationToken: cancellationToken).ConfigureAwait(false);
        await registry.RegisterAsync(
            new MemoryTools(
                serviceProvider.GetRequiredService<IMemoryService>(),
                serviceProvider.GetRequiredService<IRunStore>(),
                serviceProvider.GetService<IMemoryConfigResolver>()),
            cancellationToken: cancellationToken).ConfigureAwait(false);
        await registry.RegisterAsync(
            new SkillTools(
                serviceProvider.GetRequiredService<ISkillCatalog>(),
                serviceProvider.GetRequiredService<ISkillActivationStore>(),
                serviceProvider.GetRequiredService<IRunStore>(),
                serviceProvider.GetRequiredService<IAgentRegistry>(),
                serviceProvider.GetService<IChatSessionStore>(),
                (serviceProvider.GetService<RuntimeLimits>() ?? RuntimeLimits.Default).MaxActiveSkillsPerConversation),
            cancellationToken: cancellationToken).ConfigureAwait(false);

        // get_background_action / list_background_actions: offered to an agent only together with a background tool.
        if (serviceProvider.GetService<IBackgroundActionService>() is { } backgroundActions)
        {
            await registry.RegisterAsync(
                new BackgroundActionTools(backgroundActions, serviceProvider.GetRequiredService<IRunStore>()),
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }
    }
}
