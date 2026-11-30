using Lari.AI.Core.Modules.Domain;

namespace Lari.AI.Core.Observability.Domain;

/// <summary>
/// A snapshot of the state of the host.
/// </summary>
/// <param name="Version">Version of the host.</param>
/// <param name="ServerTime">Server time (UTC) when the snapshot was taken.</param>
/// <param name="AgentCount">Number of registered agents.</param>
/// <param name="ToolCount">Number of registered tools.</param>
/// <param name="ProviderCount">Number of registered model providers.</param>
/// <param name="IsRagEnabled">Whether knowledge retrieval (RAG) is enabled.</param>
/// <param name="EnabledFeatures">Names of the enabled features.</param>
/// <param name="ComponentStatus">Status text of each component, by component name.</param>
/// <param name="Modules">The registered modules.</param>
public sealed record LariSystemStatus(
    string Version,
    DateTime ServerTime,
    int AgentCount,
    int ToolCount,
    int ProviderCount,
    bool IsRagEnabled,
    IReadOnlyList<string> EnabledFeatures,
    IReadOnlyDictionary<string, string> ComponentStatus,
    IReadOnlyList<ModuleDescriptor> Modules);
