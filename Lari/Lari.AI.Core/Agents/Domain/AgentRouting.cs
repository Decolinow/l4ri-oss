namespace Lari.AI.Core.Agents.Domain;

/// <summary>Identifies the role an agent plays in the library topology.</summary>
public enum AgentKind
{
    /// <summary>A custom agent created by a person or a host.</summary>
    Custom = 0,
    /// <summary>An agent seeded by a module.</summary>
    Module = 1,
    /// <summary>The built-in default orchestrator, which routes requests to other agents.</summary>
    BuiltInDefaultOrchestrator = 2
}

/// <summary>Controls how an agent discovers delegation targets.</summary>
public enum AgentDelegationMode
{
    /// <summary>Only the agents listed in <see cref="AgentDefinition.DelegationTargets"/>.</summary>
    Explicit = 0,
    /// <summary>Every agent visible to the tenant.</summary>
    AllVisibleAgents = 1,
    /// <summary>Only the first-level agents of the topology.</summary>
    FirstLevelAgents = 2
}

/// <summary>A compact, safe-to-place-in-a-prompt description of a knowledge base.</summary>
public sealed record KnowledgeBaseSummary(string Name, string Description);

/// <summary>A compact routing entry exposed to the default orchestrator.</summary>
public sealed record AgentRoutingSummary(
    AgentId Id,
    string Name,
    string Description,
    string? OwnerModule,
    IReadOnlyList<string> Capabilities,
    IReadOnlyList<KnowledgeBaseSummary> KnowledgeBases)
{
    /// <summary>How many capabilities the agent has before the limit of the routing context; <see langword="null"/> when not counted.</summary>
    public int? TotalCapabilities { get; init; }

    /// <summary>How many knowledge bases the agent has before the limit of the routing context; <see langword="null"/> when not counted.</summary>
    public int? TotalKnowledgeBases { get; init; }
}

/// <summary>A stable snapshot of the first-level agent topology for one tenant/user.</summary>
public sealed record AgentTopologySnapshot(
    IReadOnlyList<AgentRoutingSummary> FirstLevelAgents,
    DateTimeOffset GeneratedAt,
    string Version)
{
    /// <summary>How many first-level agents exist before the limit of the routing context; <see langword="null"/> when not counted.</summary>
    public int? TotalFirstLevelAgents { get; init; }
}

/// <summary>Hard limits that keep routing context bounded and predictable.</summary>
public sealed record AgentRoutingContextOptions
{
    /// <summary>Maximum number of agents listed in the routing context; the context says how many more exist. Default 100.</summary>
    public int MaxAgents { get; init; } = 100;
    /// <summary>Maximum number of knowledge bases listed per agent; the context says how many more exist. Default 20.</summary>
    public int MaxKnowledgeBasesPerAgent { get; init; } = 20;
    /// <summary>
    /// Maximum number of capabilities listed per agent; the context says how many more exist. Default 20; values below 0 are treated as 0.
    /// </summary>
    public int MaxCapabilitiesPerAgent { get; init; } = 20;
    /// <summary>
    /// Maximum length, in characters, of an agent's name and description in the routing context. Default 600.
    /// </summary>
    public int MaxAgentDescriptionCharacters { get; init; } = 600;
    /// <summary>
    /// Maximum length, in characters, of a knowledge base description in the routing context. Default 400.
    /// </summary>
    public int MaxKnowledgeBaseDescriptionCharacters { get; init; } = 400;
    /// <summary>
    /// Maximum length, in characters, of the whole routing context. Default 24000; values below 0 are treated as 0.
    /// </summary>
    public int MaxContextCharacters { get; init; } = 24_000;
}
