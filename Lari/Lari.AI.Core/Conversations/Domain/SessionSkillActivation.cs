using Lari.AI.Core.Agents.Domain;

namespace Lari.AI.Core.Conversations.Domain;

/// <summary>
/// A catalog skill an agent read with <c>read_skill</c> and that stays active for the rest of the conversation. The entry records
/// what was activated (agent, key, version and the tenant that owns the resolved definition, empty for a shared one) so a later run
/// can tell that the binding, the skill or its owner changed. The position in <see cref="ChatSession.ActiveSkills"/> is the order
/// of first activation, which is the order the skill tools are offered in.
/// </summary>
/// <param name="AgentId">The agent whose binding granted the skill; bindings are per agent.</param>
/// <param name="SkillKey">The catalog key as the catalog returned it.</param>
/// <param name="Version">The version of the skill when it was read.</param>
/// <param name="SkillTenantId">The tenant that owns the resolved definition; empty for a system-shared skill.</param>
/// <param name="ActivatedAt">When the skill was first activated in the conversation.</param>
public sealed record SessionSkillActivation(
    AgentId AgentId,
    string SkillKey,
    int Version,
    string SkillTenantId,
    DateTimeOffset ActivatedAt);

/// <summary>The result of recording a skill activation on a chat session.</summary>
public enum SkillActivationOutcome
{
    /// <summary>The skill was added to the conversation's active skills.</summary>
    Activated,

    /// <summary>The same agent already had the skill active in the conversation; nothing changed.</summary>
    AlreadyActive,

    /// <summary>The conversation already holds the maximum number of active skills; nothing changed.</summary>
    LimitReached,

    /// <summary>The session does not exist for the tenant; nothing was recorded.</summary>
    SessionNotFound
}

/// <summary>Key comparison shared by the session stores for <see cref="SessionSkillActivation"/> entries.</summary>
public static class SessionSkillMatch
{
    /// <summary>True when <paramref name="entry"/> is the activation of <paramref name="skillKey"/> (case-insensitive) by <paramref name="agentId"/>.</summary>
    public static bool Same(SessionSkillActivation entry, AgentId agentId, string skillKey)
        => entry.AgentId.Value == agentId.Value
            && string.Equals(entry.SkillKey, skillKey.Trim(), StringComparison.OrdinalIgnoreCase);
}
