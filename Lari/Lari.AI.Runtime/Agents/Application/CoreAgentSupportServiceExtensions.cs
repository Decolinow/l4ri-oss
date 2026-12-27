using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Core.Placeholders.Ports;
using Lari.AI.Core.Prompts.Ports;
using Lari.AI.Core.Secrets.Ports;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.Agents.Execution;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Placeholders.Application;
using Lari.AI.Runtime.Tools.Pipeline;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Registers generic agent hooks and placeholder expansion for LARI hosts.
/// Hosts continue to own the stores, authorization policy, and tool registry.
/// </summary>
public static class CoreAgentSupportServiceExtensions
{
    /// <summary>
    /// Adds default hook and placeholder services without replacing host overrides.
    /// </summary>
    public static IServiceCollection AddLariCoreAgentSupportServices(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        // The hook executor and placeholder tools call tools through the pipeline; a host that built its own tool
        // stack without AddLariCoreToolingServices still gets one over its registered invoker.
        services.TryAddSingleton<IToolCallPipeline>(ToolCallPipelineFactory.Create);
        services.TryAddSingleton(provider => HookAuthoringOptions.FromConfiguration(provider.GetService<IConfiguration>()));
        services.TryAddSingleton<IHookExecutor, DefaultHookExecutor>();
        services.TryAddSingleton(provider => HookServiceOptions.FromConfiguration(provider.GetService<IConfiguration>()));
        services.TryAddSingleton<IHookService, DefaultHookService>();
        services.TryAddSingleton<IPlaceholderTextSubstitutionService>(provider =>
            DefaultPlaceholderTextSubstitutionService.CreateDefault(
                provider.GetRequiredService<IPlaceholderRegistry>(),
                new DeferredToolCallPipeline(provider),
                provider.GetRequiredService<ISecretStore>(),
                provider.GetRequiredService<ISecretEncryptionService>(),
                moduleConfigStore: provider.GetService<IModuleConfigStore>(),
                runtimeProviders: provider.GetServices<IRuntimePlaceholderProvider>(),
                promptCatalog: provider.GetRequiredService<IPromptCatalog>(),
                systemSettings: provider.GetService<Lari.AI.Core.Identity.Ports.ISystemSettingsStore>(),
                clock: provider.GetService<TimeProvider>()));

        return services;
    }
}
