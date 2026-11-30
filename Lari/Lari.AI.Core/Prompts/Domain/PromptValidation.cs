using System.Text.RegularExpressions;

namespace Lari.AI.Core.Prompts.Domain;

/// <summary>Validation rules of prompt definitions.</summary>
public static partial class PromptValidation
{
    /// <summary>Longest prompt content, in characters.</summary>
    public const int MaxContentCharacters = 64_000;
    /// <summary>Deepest nesting of prompts that include other prompts.</summary>
    public const int MaxExpansionDepth = 8;

    [GeneratedRegex(@"^[a-z0-9]+(?:[._-][a-z0-9]+)*$", RegexOptions.CultureInvariant)]
    private static partial Regex KeyPattern();

    /// <summary>
    /// Throws <see cref="ArgumentException"/> when the key is not lower case letters, digits and <c>.</c>, <c>_</c> or <c>-</c>, when the content is empty or too long, when the owner module is blank, or when the version is below 1.
    /// </summary>
    public static void EnsureValid(PromptDefinition prompt)
    {
        ArgumentNullException.ThrowIfNull(prompt);

        if (string.IsNullOrWhiteSpace(prompt.Key) || !KeyPattern().IsMatch(prompt.Key))
        {
            throw new ArgumentException(
                "Prompt keys must be lowercase and contain only letters, numbers, '.', '_' or '-'.",
                nameof(prompt));
        }

        if (string.IsNullOrWhiteSpace(prompt.Content))
        {
            throw new ArgumentException("Prompt content is required.", nameof(prompt));
        }

        if (prompt.Content.Length > MaxContentCharacters)
        {
            throw new ArgumentException(
                $"Prompt content cannot exceed {MaxContentCharacters} characters.",
                nameof(prompt));
        }

        if (string.IsNullOrWhiteSpace(prompt.OwnerModule))
        {
            throw new ArgumentException("Prompt owner module is required.", nameof(prompt));
        }

        if (prompt.Version < 1)
        {
            throw new ArgumentException("Prompt version must be greater than zero.", nameof(prompt));
        }
    }
}
