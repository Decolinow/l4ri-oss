using Lari.AI.Core.Tools.Domain;
using Microsoft.Extensions.AI;

namespace Lari.AI.Core.Agents.Domain;

/// <summary>
/// Identifier of an agent. It stays the same across the versions of one agent; see <see cref="AgentVersionId"/>.
/// </summary>
/// <param name="Value">The underlying GUID.</param>
public sealed record AgentId(Guid Value)
{
    /// <summary>Creates an identifier from a new time-ordered (version 7) GUID.</summary>
    public static AgentId Create() => new(Guid.CreateVersion7());
}

/// <summary>
/// The stored definition of an agent: identity, model settings, instructions, tools, delegation rules and governance flags. A record: changes are made with <c>with</c> copies that carry a new <see cref="VersionId"/>.
/// </summary>
public sealed record AgentDefinition
{
    /// <summary>Stable identifier of the agent across its versions.</summary>
    public required AgentId Id { get; init; }
    /// <summary>
    /// Identifier of this version of the definition; a new one is issued whenever the definition changes.
    /// </summary>
    public required AgentVersionId VersionId { get; init; }
    /// <summary>Display name shown to users and to delegating agents.</summary>
    public required string Name { get; init; }
    /// <summary>
    /// Short description of what the agent does. Delegating agents and routing summaries show it, so it should say when to pick this agent.
    /// </summary>
    public required string Description { get; init; }
    /// <summary>Owning tenant. An empty value marks a system-shared definition visible to every tenant.</summary>
    public required string TenantId { get; init; }
    /// <summary>
    /// The role the agent plays in the library topology. Defaults to <see cref="AgentKind.Custom"/>.
    /// </summary>
    public AgentKind Kind { get; init; } = AgentKind.Custom;
    /// <summary>
    /// How the agent discovers delegation targets. Defaults to <see cref="AgentDelegationMode.Explicit"/>: only <see cref="DelegationTargets"/>.
    /// </summary>
    public AgentDelegationMode DelegationMode { get; init; } = AgentDelegationMode.Explicit;
    /// <summary>
    /// Name of the module that seeded the agent, or <c>null</c> for an agent no module owns (for example one a person created).
    /// </summary>
    public string? OwnerModule { get; init; }
    /// <summary>System prompt sent to the model at the start of every run. Empty by default.</summary>
    public string SystemPrompt { get; init; } = string.Empty;
    /// <summary>Execution backend. Missing values in older records resolve to Lari.</summary>
    public string ExecutionKind { get; init; } = AgentExecutionKinds.Lari;
    /// <summary>
    /// Identifier of the execution profile used when <see cref="ExecutionKind"/> is an external backend; <c>null</c> for the default profile or for the Lari backend.
    /// </summary>
    public string? ExecutionProfileId { get; init; }
    /// <summary>
    /// Identifier of the provider connection used by an external backend; <c>null</c> when the backend uses its profile default or the agent runs on Lari.
    /// </summary>
    public string? ProviderConnectionId { get; init; }
    /// <summary>
    /// Name of the registered chat client (provider) the agent runs against. Empty means the host default.
    /// </summary>
    public string ChatClientName { get; init; } = string.Empty;
    /// <summary>Model identifier sent to the provider. Empty means the chat client default.</summary>
    public string ModelId { get; init; } = string.Empty;
    /// <summary>Sampling temperature; <c>null</c> leaves the provider default.</summary>
    public float? Temperature { get; init; }
    /// <summary>Nucleus sampling probability mass; <c>null</c> leaves the provider default.</summary>
    public float? TopP { get; init; }
    /// <summary>
    /// Top-K sampling cutoff; <c>null</c> leaves the provider default. Providers without top-K ignore it.
    /// </summary>
    public int? TopK { get; init; }
    /// <summary>
    /// Maximum number of tokens the model may generate per response; <c>null</c> leaves the provider default.
    /// </summary>
    public int? MaxOutputTokens { get; init; }

    /// <summary>
    /// Requests the model's extended-thinking/reasoning output at this
    /// effort level. <c>null</c> (default) sends no <c>Reasoning</c> block
    /// on the request, preserving today's behavior and cost profile.
    /// </summary>
    public ReasoningEffort? ReasoningEffort { get; init; }

    /// <summary>How much of the reasoning content the provider should return.</summary>
    public ReasoningOutput? ReasoningOutput { get; init; }

    /// <summary>
    /// Provider settings for this agent only: module parameter name to value, applied over the provider's tenant (module)
    /// configuration when the chat client is built for a run of this agent. Only parameters the provider module marks
    /// agent-overridable are accepted (see <see cref="AgentProviderOptions"/>); empty (the default, and for every record
    /// stored before the member existed) changes nothing. They belong to <see cref="ChatClientName"/>: a run that uses a
    /// different provider does not apply them.
    /// </summary>
    public IReadOnlyDictionary<string, string>? ProviderOptions { get; init; }

    /// <summary>
    /// Optional JSON Schema the final answer must follow. <c>null</c> (default, and for every record stored before the
    /// member existed) keeps free-text answers and sends nothing extra to the model. Applies to the native model loop;
    /// CLI agents use the profile <c>OutputSchema</c> instead.
    /// </summary>
    public AgentResponseSchema? ResponseSchema { get; init; }
    /// <summary>
    /// Whether the agent can be run. A disabled agent stays stored but is refused at run time. Defaults to <c>true</c>.
    /// </summary>
    public bool IsEnabled { get; init; } = true;

    /// <summary>
    /// Catalog skills (<c>Lari.AI.Core.Skills.Domain.SkillDefinition</c>)
    /// this agent may search/read via the built-in <c>search_skills</c>/
    /// <c>read_skill</c> tools. The catalog is tenant-wide; visibility is
    /// per-agent opt-in through this list.
    /// </summary>
    public IReadOnlyList<AgentSkillBinding> SkillBindings { get; init; } = Array.Empty<AgentSkillBinding>();
    /// <summary>
    /// Sub-agents defined inline in this agent (name, description, optional prompt). Empty by default.
    /// </summary>
    public IReadOnlyList<AgentSubagentDefinition> SubAgents { get; init; } = Array.Empty<AgentSubagentDefinition>();
    /// <summary>
    /// Tools the agent may call. Empty by default; skills can add more through <see cref="SkillBindings"/>.
    /// </summary>
    public IReadOnlyList<ToolDescriptor> Tools { get; init; } = Array.Empty<ToolDescriptor>();

    /// <summary>
    /// Other agents this agent is allowed to delegate to. A model-requested delegation to any agent not listed here is
    /// rejected before execution, regardless of that agent's own policy.
    /// </summary>
    public IReadOnlyList<AgentId> DelegationTargets { get; init; } = Array.Empty<AgentId>();
    /// <summary>When enabled, also exposes currently registered tenant agents as delegation targets.</summary>
    public bool AutoDelegateToAllAgents { get; init; }
    /// <summary>Names of the knowledge bases (RAG collections) the agent may search. Empty by default.</summary>
    public IReadOnlyList<string> KnowledgeBases { get; init; } = Array.Empty<string>();
    /// <summary>Hooks that run when the matching run events occur. Empty by default.</summary>
    public IReadOnlyList<AgentHookDefinition> Hooks { get; init; } = Array.Empty<AgentHookDefinition>();
    /// <summary>Free-form labels for filtering and grouping agents. Empty by default.</summary>
    public IReadOnlyList<string> Tags { get; init; } = Array.Empty<string>();

    /// <summary>
    /// Optional tenant-scoped RAG policy template that overrides the collection
    /// and module-derived retrieval configuration for this agent.
    /// </summary>
    public Guid? RagPolicyId { get; init; }

    /// <summary>
    /// Optional tenant-scoped memory policy template that overrides the tenant
    /// default memory configuration for this agent.
    /// </summary>
    public Guid? MemoryPolicyId { get; init; }

    // Governance and Security
    /// <summary>
    /// Highest risk class of the agent's own actions. Defaults to <see cref="ToolRisk.ReadOnly"/>.
    /// </summary>
    public ToolRisk Risk { get; init; } = ToolRisk.ReadOnly;
    /// <summary>
    /// Whether runs of this agent need an approval before calls that its policy marks as requiring one. Defaults to <c>false</c>.
    /// </summary>
    public bool RequiresApproval { get; init; } = false;
    /// <summary>
    /// Roles of which the caller needs at least one to run the agent; empty means no role requirement.
    /// </summary>
    public IReadOnlyList<string> RequiredRoles { get; init; } = Array.Empty<string>();
    /// <summary>
    /// Access profiles of which the caller needs at least one to run the agent; empty means no profile requirement.
    /// </summary>
    public IReadOnlyList<string> RequiredProfiles { get; init; } = Array.Empty<string>();

    /// <summary>
    /// When this version of the definition was created (UTC). Defaults to the creation time of the instance. Stores pick the current version of
    /// an agent as the one with the latest value, so every new version must carry a later value than the one it replaces.
    /// </summary>
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;

    /// <summary>
    /// When the agent was first created (UTC), carried unchanged through its later versions. <c>null</c> on the first version and on versions
    /// stored before this value existed, where <see cref="CreatedAt"/> is the answer.
    /// </summary>
    public DateTimeOffset? OriginalCreatedAt { get; init; }

    /// <summary>
    /// For a module-seeded agent: a hash of the seed content it was registered from.
    ///
    /// This is what makes "has anybody edited this agent?" answerable. A module refreshes a seeded
    /// agent only when the agent's current content still hashes to this value — that is, when it is
    /// exactly as the module left it. The moment a person changes a prompt, the hashes diverge and
    /// the module stops touching it, which is the same rule the skill catalog already applies
    /// through <c>UpdatedBy</c>.
    ///
    /// Null on a custom agent, and on a seeded agent registered before stamping existed.
    /// </summary>
    public string? SeedContentHash { get; init; }
}

/// <summary>Well-known values of <see cref="AgentDefinition.ExecutionKind"/>.</summary>
public static class AgentExecutionKinds
{
    /// <summary>Runs on the Lari runtime itself with the configured chat client.</summary>
    public const string Lari = "lari";
    /// <summary>Runs on the Claude Code command-line backend.</summary>
    public const string ClaudeCode = "claude-code";
    /// <summary>Runs on the Codex command-line backend.</summary>
    public const string Codex = "codex";
    /// <summary>Runs on the OpenCode command-line backend.</summary>
    public const string OpenCode = "opencode";
}

/// <summary>Helpers to build and compare <see cref="AgentDefinition"/> values.</summary>
public static class AgentDefinitions
{
    /// <summary>
    /// A hash over the fields a module seed owns, used to tell a seeded agent nobody has touched
    /// from one a person has customised.
    ///
    /// Deliberately narrow: identity, timestamps, enablement and provider settings belong to the
    /// tenant and the registry, so a tenant switching provider or disabling an agent must not read
    /// as an edit that freezes it on an old prompt. What the module owns is what it says the agent
    /// is and what it may reach.
    /// </summary>
    public static string ComputeSeedContentHash(AgentDefinition agent)
    {
        ArgumentNullException.ThrowIfNull(agent);

        // A separator that cannot occur inside any of the joined values, so two different field
        // splits cannot hash the same.
        const string Separator = "\u001f";
        var content = string.Join(
            Separator,
            agent.Name,
            agent.Description,
            agent.SystemPrompt,
            string.Join(',', agent.SkillBindings.Select(binding => binding.SkillKey)),
            string.Join(',', agent.Tags),
            agent.Risk.ToString(),
            agent.OwnerModule ?? string.Empty);

        return Convert.ToHexStringLower(
            System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(content)));
    }

    /// <summary>
    /// Whether <paramref name="stored"/> is still exactly as its module left it. False for an agent
    /// a person has edited, and for one registered before stamping existed — the caller decides what
    /// to do about the second case, since "unknown" is not "edited".
    /// </summary>
    public static bool MatchesItsSeed(AgentDefinition stored)
    {
        ArgumentNullException.ThrowIfNull(stored);
        return stored.SeedContentHash is { Length: > 0 }
            && string.Equals(stored.SeedContentHash, ComputeSeedContentHash(stored), StringComparison.Ordinal);
    }

    /// <summary>
    /// Builds an enabled definition with fresh <see cref="AgentDefinition.Id"/> and <see cref="AgentDefinition.VersionId"/>. Omitted lists become empty; <paramref name="delegationMode"/> defaults to <see cref="AgentDelegationMode.AllVisibleAgents"/> when <paramref name="autoDelegateToAllAgents"/> is set and to <see cref="AgentDelegationMode.Explicit"/> otherwise.
    /// </summary>
    public static AgentDefinition CreateDefault(
        string name,
        string description,
        string? systemPrompt = null,
        IReadOnlyList<AgentSkillBinding>? skillBindings = null,
        IReadOnlyList<AgentSubagentDefinition>? subAgents = null,
        IReadOnlyList<ToolDescriptor>? tools = null,
        IReadOnlyList<string>? knowledgeBases = null,
        IReadOnlyList<AgentHookDefinition>? hooks = null,
        string chatClientName = "",
        string modelId = "",
        ToolRisk risk = ToolRisk.ReadOnly,
        bool requiresApproval = false,
        IReadOnlyList<string>? requiredRoles = null,
        IReadOnlyList<string>? requiredProfiles = null,
        IReadOnlyList<AgentId>? delegationTargets = null,
        Guid? ragPolicyId = null,
        Guid? memoryPolicyId = null,
        bool autoDelegateToAllAgents = false,
        AgentKind kind = AgentKind.Custom,
        AgentDelegationMode? delegationMode = null,
        string? ownerModule = null,
        string tenantId = "") =>

        new()
        {
            Id = AgentId.Create(),
            VersionId = AgentVersionId.Create(),
            Name = name,
            Description = description,
            Kind = kind,
            DelegationMode = delegationMode ?? (autoDelegateToAllAgents
                ? AgentDelegationMode.AllVisibleAgents
                : AgentDelegationMode.Explicit),
            OwnerModule = ownerModule,
            TenantId = tenantId,

            SystemPrompt = systemPrompt ?? string.Empty,
            ChatClientName = chatClientName,
            ModelId = modelId,
            SkillBindings = skillBindings ?? Array.Empty<AgentSkillBinding>(),
            SubAgents = subAgents ?? Array.Empty<AgentSubagentDefinition>(),
            Tools = tools ?? Array.Empty<ToolDescriptor>(),
            KnowledgeBases = knowledgeBases ?? Array.Empty<string>(),
            Hooks = hooks ?? Array.Empty<AgentHookDefinition>(),
            Tags = Array.Empty<string>(),
            Risk = risk,
            RequiresApproval = requiresApproval,
            RequiredRoles = requiredRoles ?? Array.Empty<string>(),
            RequiredProfiles = requiredProfiles ?? Array.Empty<string>(),
            DelegationTargets = delegationTargets ?? Array.Empty<AgentId>(),
            AutoDelegateToAllAgents = autoDelegateToAllAgents,
            RagPolicyId = ragPolicyId,
            MemoryPolicyId = memoryPolicyId
        };
}
