using Lari.AI.Core.Skills.Domain;
using Lari.AI.Core.Tools.Domain;

namespace Lari.AI.Core.Agents.Domain;

/// <summary>
/// Conservative migration for agents seeded before workflow skills existed.
/// It only migrates an agent when its identity, risk and complete tool-name set
/// still match the module seed; customized agents are left untouched.
/// </summary>
public static class AgentSkillMigration
{
    /// <summary>
    /// Whether <paramref name="current"/> is an agent seeded before skills existed that nobody has changed: no skill bindings, the same name, description, kind, owner module and risk as <paramref name="seed"/>, and a tool-name set equal to the tools of the seed's enabled skills.
    /// </summary>
    public static bool IsUntouchedToolSeed(
        AgentDefinition current,
        AgentDefinition seed,
        IReadOnlyList<SkillDefinition> skills)
    {
        if (current.SkillBindings.Count > 0
            || current.Tools.Count == 0
            || seed.SkillBindings.Count == 0
            || !string.Equals(current.Name, seed.Name, StringComparison.Ordinal)
            || !string.Equals(current.Description, seed.Description, StringComparison.Ordinal)
            || current.Kind != seed.Kind
            || !string.Equals(current.OwnerModule, seed.OwnerModule, StringComparison.OrdinalIgnoreCase)
            || current.Risk != seed.Risk)
        {
            return false;
        }

        var expectedToolNames = seed.SkillBindings
            .Where(binding => binding.IsEnabled)
            .SelectMany(binding => skills
                .Where(skill => skill.IsEnabled
                    && string.Equals(skill.Key, binding.SkillKey, StringComparison.OrdinalIgnoreCase))
                .SelectMany(skill => skill.AllowedTools))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var currentToolNames = current.Tools
            .Select(tool => tool.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        return expectedToolNames.Count > 0 && currentToolNames.SetEquals(expectedToolNames);
    }

    /// <summary>
    /// Returns <paramref name="current"/> moved to the skill-based shape of <paramref name="seed"/>, with a new <see cref="AgentVersionId"/>. Call it only after <see cref="IsUntouchedToolSeed"/> returned <c>true</c>.
    /// </summary>
    public static AgentDefinition Apply(
        AgentDefinition current,
        AgentDefinition seed)
        => current with
        {
            VersionId = AgentVersionId.Create(),
            SkillBindings = seed.SkillBindings,
            Tools = Array.Empty<ToolDescriptor>(),
            SystemPrompt = EnsureSkillContext(current.SystemPrompt),
            CreatedAt = DateTimeOffset.UtcNow
        };

    private static string EnsureSkillContext(string prompt)
    {
        if (prompt.Contains("${{agent.skillIndex}}", StringComparison.Ordinal))
        {
            return prompt;
        }

        return $"{prompt.TrimEnd()}\n\n<AVAILABLE_SKILLS>\n${{agent.skillIndex}}\n</AVAILABLE_SKILLS>\n\nActivate the matching skill before using the module tools; preserve approval, tenant-scope and evidence rules.";
    }
}
