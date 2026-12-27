namespace Lari.AI.Core.Agents.Domain;

/// <summary>
/// Associates an agent with a catalog <c>SkillDefinition</c> (see
/// <c>Lari.AI.Core.Skills.Domain.SkillDefinition</c>) by key. An agent can
/// only search/read skills it is explicitly bound to here — the catalog
/// itself is tenant-wide, but visibility is per-agent opt-in.
/// </summary>
public sealed record AgentSkillBinding(string SkillKey)
{
    /// <summary>
    /// Whether the skill applies to the agent. Defaults to <c>true</c>; a disabled binding is kept but contributes no tools or instructions.
    /// </summary>
    public bool IsEnabled { get; init; } = true;

    /// <summary>
    /// Optional per-agent narrowing of the skill's own
    /// <c>SkillDefinition.AllowedTools</c>. When set, only the intersection
    /// is granted on <c>read_skill</c>. This can only narrow, never widen,
    /// what the skill itself declares.
    /// </summary>
    public IReadOnlyList<string>? ToolOverride { get; init; }

    /// <summary>
    /// When <c>true</c> the skill is active from the first turn of every run of the agent, with no <c>read_skill</c> round: its
    /// instructions are added to the system prompt, its tools are offered, and <c>${{agent.skillIndex}}</c> no longer lists it.
    /// Use it for the one or two skills an agent needs on almost every turn; a large instruction body costs its tokens on every
    /// model call. Defaults to <c>false</c> (the model reads the skill when it needs it).
    /// </summary>
    public bool PreActivated { get; init; }
}
