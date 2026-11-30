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
}
