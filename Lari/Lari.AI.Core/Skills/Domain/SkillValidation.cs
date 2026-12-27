using System.Text.RegularExpressions;

namespace Lari.AI.Core.Skills.Domain;

/// <summary>The rules a <see cref="SkillDefinition"/> must meet before a catalog stores it.</summary>
public static partial class SkillValidation
{
    /// <summary>Longest <see cref="SkillDefinition.Instructions"/> in characters.</summary>
    public const int MaxInstructionsCharacters = 64_000;
    /// <summary>Longest <see cref="SkillDefinition.Description"/> in characters; the description is always in the model context, so it stays short.</summary>
    public const int MaxDescriptionCharacters = 400;

    /// <summary>Longest <see cref="SkillDefinition.Key"/> in characters.</summary>
    public const int MaxKeyCharacters = 128;
    /// <summary>Longest <see cref="SkillDefinition.DisplayName"/> in characters.</summary>
    public const int MaxDisplayNameCharacters = 200;
    /// <summary>Most <see cref="SkillDefinition.Tags"/> a skill may have. Tags are matched by <c>search_skills</c> like the name, so they also carry synonyms and the name in another language.</summary>
    public const int MaxTags = 32;
    /// <summary>Longest tag in characters.</summary>
    public const int MaxTagCharacters = 64;
    /// <summary>Most <see cref="SkillDefinition.AllowedTools"/> a skill may grant.</summary>
    public const int MaxAllowedTools = 64;
    /// <summary>Longest allowed tool name in characters.</summary>
    public const int MaxAllowedToolCharacters = 200;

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

        if (skill.Key.Length > MaxKeyCharacters)
        {
            throw new ArgumentException($"Skill keys cannot exceed {MaxKeyCharacters} characters.", nameof(skill));
        }

        if (skill.DisplayName is { Length: > MaxDisplayNameCharacters })
        {
            throw new ArgumentException($"Skill display name cannot exceed {MaxDisplayNameCharacters} characters.", nameof(skill));
        }

        if (skill.Tags.Count > MaxTags)
        {
            throw new ArgumentException($"A skill can have at most {MaxTags} tags.", nameof(skill));
        }

        if (skill.Tags.Any(tag => string.IsNullOrWhiteSpace(tag) || tag.Length > MaxTagCharacters))
        {
            throw new ArgumentException($"Skill tags cannot be blank or exceed {MaxTagCharacters} characters.", nameof(skill));
        }

        if (skill.AllowedTools.Count > MaxAllowedTools)
        {
            throw new ArgumentException($"A skill can grant at most {MaxAllowedTools} tools.", nameof(skill));
        }

        if (skill.AllowedTools.Any(tool => tool is { Length: > MaxAllowedToolCharacters }))
        {
            throw new ArgumentException($"Skill allowed tool names cannot exceed {MaxAllowedToolCharacters} characters.", nameof(skill));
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
