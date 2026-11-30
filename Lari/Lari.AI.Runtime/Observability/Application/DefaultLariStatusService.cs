using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Core.Observability.Domain;
using Lari.AI.Core.Observability.Ports;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using System.Reflection;

namespace Lari.AI.Runtime.Observability.Application;

/// <summary>
/// Reports the status of the host from the registries of agents, tools, providers and modules, and from the retrieval service when there is one.
/// </summary>
public sealed class DefaultLariStatusService : ILariStatusService
{
    private readonly IAgentRegistry _agentRegistry;
    private readonly IToolRegistry _toolRegistry;
    private readonly IProviderStore _providerStore;
    private readonly IModuleRegistry _moduleRegistry;
    private readonly IRagService? _ragService;

    /// <summary>
    /// Creates the service; the retrieval service is optional and its absence is reported as retrieval being off.
    /// </summary>
    public DefaultLariStatusService(
        IAgentRegistry agentRegistry,
        IToolRegistry toolRegistry,
        IProviderStore providerStore,
        IModuleRegistry moduleRegistry,
        IRagService? ragService = null)
    {
        _agentRegistry = agentRegistry;
        _toolRegistry = toolRegistry;
        _providerStore = providerStore;
        _moduleRegistry = moduleRegistry;
        _ragService = ragService;
    }

    /// <inheritdoc />
    public async ValueTask<LariSystemStatus> GetStatusAsync(CancellationToken ct = default)
    {
        var providers = await _providerStore.ListAsync(ct);
        var tools = await _toolRegistry.ListAsync(ToolQuery.All, string.Empty, ct);

        // The status endpoint is also the readiness signal shown by the admin UI. Returning a
        // hard-coded zero made a healthy registry look empty (and made it impossible to tell a
        // missing tenant initialization data from a status-reporting bug). Count the latest visible definition
        // for every agent; disabled historical versions are already collapsed by the registry.
        var agentCount = (await _agentRegistry.ListAsync(string.Empty, ct))
            .Count(agent => agent.IsEnabled);

        var features = new List<string> { "StandardRuntime" };
        if (_ragService != null) features.Add("RAG");

        var componentStatus = new Dictionary<string, string>
        {
            ["AgentRegistry"] = "OK",
            ["ToolRegistry"] = "OK",
            ["ProviderStore"] = "OK"
        };

        var modules = _moduleRegistry.ListRegistered()
            .OrderBy(module => module.Category)
            .ThenBy(module => module.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return new LariSystemStatus(
            Version: ResolvePackageVersion(),
            ServerTime: DateTime.UtcNow,
            AgentCount: agentCount,
            ToolCount: tools.Count,
            ProviderCount: providers.Count,
            IsRagEnabled: _ragService != null,
            EnabledFeatures: features,
            ComponentStatus: componentStatus,
            Modules: modules
        );
    }

    private static string ResolvePackageVersion()
    {
        var assembly = typeof(DefaultLariStatusService).Assembly;
        var version = assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;

        if (string.IsNullOrWhiteSpace(version))
            return assembly.GetName().Version?.ToString(3) ?? "0.0.0";

        var buildMetadataStart = version.IndexOf('+');
        return buildMetadataStart < 0 ? version : version[..buildMetadataStart];
    }
}
