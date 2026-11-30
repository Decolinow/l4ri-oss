using Lari.AI.Core.Skills.Domain;

namespace Lari.AI.Core.Skills.Ports;

/// <summary>
/// Result of decoding one <c>SKILL.md</c> document. <see cref="Warnings"/>
/// covers recoverable issues (an unknown frontmatter key, an unparsable
/// <c>version</c> defaulted to 1) that do not block the import — see
/// <see cref="SkillMarkdownFormatException"/> for what does.
/// </summary>
/// <param name="Skill">The decoded definition, with the host-assigned fields at their defaults.</param>
/// <param name="Warnings">Recoverable issues found while decoding, empty when clean.</param>
public sealed record SkillMarkdownDecodeResult(
    SkillDefinition Skill,
    IReadOnlyList<string> Warnings);

/// <summary>
/// Converts between <see cref="SkillDefinition"/> and the market-standard
/// <c>SKILL.md</c> format (YAML frontmatter and a Markdown body).
/// Host-assigned fields with no
/// counterpart in the portable format (<see cref="SkillDefinition.OwnerModule"/>,
/// <see cref="SkillDefinition.TenantId"/>, <see cref="SkillDefinition.IsEnabled"/>,
/// timestamps) are not part of the encoded document and are defaulted on
/// decode.
/// </summary>
public interface ISkillMarkdownCodec
{
    /// <summary>Writes the skill as a <c>SKILL.md</c> document; decoding the result gives back the same key, description, tools, tags, version and body.</summary>
    string Encode(SkillDefinition skill);

    /// <summary>Reads a <c>SKILL.md</c> document.</summary>
    /// <exception cref="Lari.AI.Core.Skills.Domain.SkillMarkdownFormatException">The document has no usable frontmatter or lacks a required field.</exception>
    SkillMarkdownDecodeResult Decode(string markdown);
}
