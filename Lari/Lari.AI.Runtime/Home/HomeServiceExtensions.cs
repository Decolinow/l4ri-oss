using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Home.Domain;
using Lari.AI.Core.Home.Ports;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Core.Voice.Links;
using Lari.AI.Runtime.Tools.Infrastructure.InMemory;
using Lari.AI.Runtime.Tools.Pipeline;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Runtime.Home;

/// <summary>Registers the home tools and their policy. The host registers the home ports (client, grants, limits, audit).</summary>
public static class HomeServiceExtensions
{
    /// <summary>Adds the policy, its limits and the tools.</summary>
    public static IServiceCollection AddLariHomeRuntime(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton<HomeOptions>();
        services.TryAddSingleton<IHomeActorResolver, DefaultHomeActorResolver>();
        services.TryAddSingleton(provider => new HomeActionGuard(provider.GetService<TimeProvider>()));
        services.TryAddSingleton(provider => new HomePolicy(
            provider.GetRequiredService<IHomeAutomationClient>(),
            provider.GetRequiredService<IHomeEntityGrantStore>(),
            provider.GetRequiredService<IHomeLimitsStore>(),
            provider.GetRequiredService<IHomeAuditSink>(),
            provider.GetRequiredService<IHomeActorResolver>(),
            provider.GetRequiredService<HomeOptions>(),
            provider.GetService<TimeProvider>(),
            provider.GetService<ILogger<HomePolicy>>()));
        services.TryAddSingleton(provider => new HomeTools(
            provider.GetRequiredService<HomePolicy>(),
            provider.GetRequiredService<HomeActionGuard>(),
            provider.GetRequiredService<IHomeAutomationClient>(),
            provider.GetRequiredService<IRunStore>(),
            provider.GetService<TimeProvider>()));
        services.TryAddSingleton<ISpokenConfirmation>(provider => new HomeSpokenConfirmation(provider.GetRequiredService<HomeActionGuard>()));
        services.TryAddSingleton<IHomeShortcut>(provider => new HomeShortcut(
            provider.GetRequiredService<HomePolicy>(),
            provider.GetRequiredService<IHomeAutomationClient>(),
            provider.GetRequiredService<IAgentRegistry>(),
            provider.GetRequiredService<IToolCallPipeline>()));
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IToolPreflight, HomeApprovalPreflight>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IApprovalPreviewSource, HomeApprovalPreview>());
        return services;
    }

    /// <summary>Puts the <c>home.*</c> tools in the in-memory tool registry.</summary>
    public static async Task RegisterLariHomeToolsAsync(this IServiceProvider serviceProvider, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(serviceProvider);
        await serviceProvider.GetRequiredService<InMemoryToolRegistry>()
            .RegisterAsync(serviceProvider.GetRequiredService<HomeTools>(), cancellationToken: cancellationToken)
            .ConfigureAwait(false);
    }
}
