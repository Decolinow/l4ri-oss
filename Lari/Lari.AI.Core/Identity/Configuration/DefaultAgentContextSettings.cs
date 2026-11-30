namespace Lari.AI.Core.Identity.Configuration;

/// <summary>
/// Tenant-level controls for the bounded context that is assembled for Lari.
/// These settings control prompt metadata only; tool authorization is still
/// evaluated independently when tools are exposed and invoked.
/// </summary>
public sealed record DefaultAgentContextSettings
{
    /// <summary>Whether the default agent context is assembled. Defaults to <c>true</c>.</summary>
    public bool Enabled { get; init; } = true;
    /// <summary>Include the catalog of agents the orchestrator can route to. Defaults to <c>true</c>.</summary>
    public bool IncludeRoutingCatalog { get; init; } = true;
    /// <summary>Include the list of knowledge bases the agent can search. Defaults to <c>true</c>.</summary>
    public bool IncludeRagCollections { get; init; } = true;
    /// <summary>Include the inventory of the workspace files. Defaults to <c>true</c>.</summary>
    public bool IncludeWorkspaceInventory { get; init; } = true;
    /// <summary>Include guidance on how to search and cite retrieved content. Defaults to <c>true</c>.</summary>
    public bool IncludeRetrievalGuidance { get; init; } = true;
}
