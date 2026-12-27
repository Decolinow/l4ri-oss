using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Integrations.Mcp;
using Lari.AI.Runtime.Integrations.ManagedApi;
using Lari.AI.Runtime.Modules.Application;
using Lari.AI.Runtime.Scheduling.Application;
using Lari.AI.Runtime.Security;
using Lari.AI.Runtime.Tools.Application;
using Lari.AI.Runtime.Tools.Infrastructure.InMemory;
using Lari.AI.Runtime.Tools.Pipeline;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registers generic tool discovery, gating, invocation, and scheduling services.</summary>
public static class CoreToolingServiceExtensions
{
    /// <summary>
    /// Registers the standard in-memory and managed-tool pipeline used by LARI hosts.
    /// Persistence stores and module-specific tool providers must be registered by the host.
    /// </summary>
    /// <remarks>
    /// After building the host, call <see cref="ModuleToolRegistrar.RegisterAllAsync"/> to populate
    /// the in-memory registry. This keeps module tool registration asynchronous and outside DI setup.
    /// </remarks>
    public static IServiceCollection AddLariCoreToolingServices(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddSingleton<ManagedToolRegistry>();
        // Not an HttpClient registration: any AddHttpClient call of the host would take precedence over one.
        services.TryAddSingleton(provider => new OutboundHttpClients(
            OutboundHttpOptions.Read(provider.GetService<Microsoft.Extensions.Configuration.IConfiguration>())));
        services.TryAddSingleton<InMemoryToolRegistry>();
        services.TryAddSingleton<ModuleToolRegistrar>();
        services.TryAddSingleton<IModuleActivationService, ModuleActivationService>();
        services.TryAddSingleton<ModuleAgentCustomizationService>();
        services.AddScheduledTriggerDispatcher();
        // MCP sessions are kept between calls; remove this registration (or register null) to start a process per call.
        services.TryAddSingleton<McpSessionPool>();
        // Secret references of API tools and MCP servers, and the move of legacy raw credentials into secrets.
        services.TryAddSingleton<Lari.AI.Runtime.Integrations.IntegrationSecrets>();
        services.TryAddSingleton<Lari.AI.Runtime.Integrations.IntegrationCredentialMigrator>();
        // Remote MCP servers (http, sse): the operator policy is read from Lari:Runtime:Mcp.
        services.AddLariMcpRemoteClientFactory();
        services.TryAddSingleton(provider => ManagedApiToolOptions.Read(provider.GetService<Microsoft.Extensions.Configuration.IConfiguration>()));
        services.TryAddSingleton<ManagedToolInvoker>();

        // These wrappers intentionally become the host's effective registries so module enablement
        // and managed integrations apply consistently to core and edition-specific tools.
        services.AddSingleton<IToolRegistry>(provider =>
            new ModuleGatedToolRegistry(
                new CompositeToolRegistry(
                [
                    provider.GetRequiredService<InMemoryToolRegistry>(),
                    provider.GetRequiredService<ManagedToolRegistry>()
                ]),
                provider.GetRequiredService<IModuleEnablementStore>()));
        // GenerationScopedToolInvoker attributes the cost of generation calls a tool makes to the run that called it.
        services.AddSingleton<IToolInvoker>(provider =>
            new Lari.AI.Runtime.Billing.Generation.GenerationScopedToolInvoker(new CompositeToolInvoker(
            [
                (
                    new ModuleGatedToolRegistry(
                        provider.GetRequiredService<InMemoryToolRegistry>(),
                        provider.GetRequiredService<IModuleEnablementStore>()),
                    new DefaultToolInvoker(provider.GetRequiredService<InMemoryToolRegistry>())),
                (
                    new ModuleGatedToolRegistry(
                        provider.GetRequiredService<ManagedToolRegistry>(),
                        provider.GetRequiredService<IModuleEnablementStore>()),
                    provider.GetRequiredService<ManagedToolInvoker>())
            ])));

        // Every tool call goes through this pipeline.
        services.TryAddSingleton<IToolCallPipeline>(ToolCallPipelineFactory.Create);

        return services;
    }
}
