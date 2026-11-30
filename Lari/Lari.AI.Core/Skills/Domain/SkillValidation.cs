using System.Text.RegularExpressions;

namespace Lari.AI.Core.Skills.Domain;

/// <summary>The rules a <see cref="SkillDefinition"/> must meet before a catalog stores it.</summary>
public static partial class SkillValidation
{
    /// <summary>Longest <see cref="SkillDefinition.Instructions"/> in characters.</summary>
    public const int MaxInstructionsCharacters = 64_000;
    /// <summary>Longest <see cref="SkillDefinition.Description"/> in characters; the description is always in the model context, so it stays short.</summary>
    public const int MaxDescriptionCharacters = 400;

    [GeneratedRegex(@"^[a-z0-9]+(?:[._-][a-z0-9]+)*$", RegexOptions.CultureInvariant)]
    private static partial Regex KeyPattern();

    /// <summary>Throws when the skill breaks a rule: key pattern, required description (at most 400 characters), required instructions (at most 64000), required owner module, a positive version, no blank allowed-tool names.</summary>
    /// <exception cref="ArgumentException">A rule is broken; the message names it.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="skill"/> is <see langword="null"/>.</exception>
    public static void EnsureValid(SkillDefinition skill)
    {
        ArgumentNullException.ThrowIfNull(skill);

        if (string.IsNullOrWhiteSpace(skill.Key) || !KeyPattern().IsMatch(skill.Key))
        {
            throw new ArgumentException(
                "Skill keys must be lowercase and contain only letters, numbers, '.', '_' or '-'.",
                nameof(skill));
        }

        if (string.IsNullOrWhiteSpace(skill.Description))
        {
            throw new ArgumentException("Skill description is required.", nameof(skill));
        }

        if (skill.Description.Length > MaxDescriptionCharacters)
        {
            throw new ArgumentException(
                $"Skill description cannot exceed {MaxDescriptionCharacters} characters — it is always loaded into the model's context, keep it to one sentence.",
                nameof(skill));
        }

        if (string.IsNullOrWhiteSpace(skill.Instructions))
        {
            throw new ArgumentException("Skill instructions are required.", nameof(skill));
        }

        if (skill.Instructions.Length > MaxInstructionsCharacters)
        {
            throw new ArgumentException(
                $"Skill instructions cannot exceed {MaxInstructionsCharacters} characters.",
                nameof(skill));
        }

        if (string.IsNullOrWhiteSpace(skill.OwnerModule))
        {
            throw new ArgumentException("Skill owner module is required.", nameof(skill));
        }

        if (skill.Version < 1)
        {
            throw new ArgumentException("Skill version must be greater than zero.", nameof(skill));
        }

        if (skill.AllowedTools.Any(string.IsNullOrWhiteSpace))
        {
            throw new ArgumentException("Skill allowed tool names cannot be blank.", nameof(skill));
        }
    }
}
