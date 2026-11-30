using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Agents.Domain;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Lari.AI.Runtime.Agents.Execution.Cli;

/// <summary>Registers the command-line execution backends.</summary>
public static class CliAgentExecutionServiceExtensions
{
    /// <summary>
    /// Registers the Claude Code, Codex and OpenCode execution backends from
    /// <c>Runtime:CliAgents</c>. Nothing is registered unless <c>Enabled</c> is true,
    /// and only kinds that have at least one enabled profile get a backend.
    /// </summary>
    public static IServiceCollection AddLariCliAgentExecution(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        var options = CliAgentOptions.Load(configuration);
        options.Validate();
        if (!options.Enabled) return services;
        options.ValidateExecutables();

        services.TryAddSingleton(options);
        services.TryAddSingleton(options.BuildCatalog());
        services.TryAddSingleton<ICliApprovalStore, InMemoryCliApprovalStore>();
        services.TryAddSingleton<ICliSessionStore, InMemoryCliSessionStore>();
        services.TryAddSingleton<CliSessionCleanup>();
        services.TryAddSingleton(new CliProcessSupervisor(options.MaxConcurrentProcesses, TimeSpan.FromSeconds(options.ProcessQueueSeconds)));
        services.TryAddSingleton<CliExecutionRunner>();
        services.TryAddSingleton<ICliAttachmentPolicy, CliAttachmentPolicy>();
        services.TryAddSingleton<ICliExecutionPlanFactory, DefaultCliExecutionPlanFactory>();
        services.TryAddSingleton<ICliExecutionPlanResolver, CatalogCliExecutionPlanResolver>();
        services.AddHostedService<CliWorkspaceJanitor>();
        services.AddHostedService<CliStartupCheck>();
        // The settings a tenant may be allowed to change, as the admin console shows them.
        if (options.Profiles.Any(profile => profile.Enabled && profile.ExecutionKind == AgentExecutionKinds.ClaudeCode))
            services.AddSingleton(ClaudeCodeEnvironment.Descriptor(options.Profiles
                .Where(profile => profile.Enabled && profile.ExecutionKind == AgentExecutionKinds.ClaudeCode)
                .SelectMany(profile => profile.Connections.Where(connection => connection.Enabled).Select(connection => connection.Provider)).ToArray()));

        var kinds = options.Profiles.Where(profile => profile.Enabled)
            .Select(profile => profile.ExecutionKind).Distinct(StringComparer.Ordinal);
        foreach (var kind in kinds)
        {
            var captured = kind;
            services.AddSingleton<IAgentExecutionBackend>(provider => new CliAgentExecutionBackend(
                captured,
                provider.GetRequiredService<CliExecutionRunner>(),
                provider.GetRequiredService<ICliExecutionPlanResolver>()));
        }
        return services;
    }
}
