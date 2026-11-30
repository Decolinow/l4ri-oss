namespace Lari.AI.Core.Skills.Domain;

/// <summary>
/// Thrown by <see cref="Lari.AI.Core.Skills.Ports.ISkillMarkdownCodec.Decode"/>
/// when the input cannot be parsed at all (no frontmatter block, or a
/// required frontmatter field — <c>name</c>/<c>description</c> — is
/// missing). Unknown frontmatter keys or a missing optional field are
/// reported as warnings instead, not this exception.
/// </summary>
public sealed class SkillMarkdownFormatException(string message) : Exception(message);
