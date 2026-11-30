using System.Text;
using Lari.AI.Core.Skills.Domain;
using Lari.AI.Core.Skills.Ports;

namespace Lari.AI.Core.Skills.Markdown;

/// <summary>
/// Default <see cref="ISkillMarkdownCodec"/>. Hand-rolled rather than a
/// general YAML parser: the frontmatter this format needs is a small, fixed
/// set of flat scalar/list keys, and no YAML library is already a transitive dependency of this
/// solution.
/// </summary>
public sealed class SkillMarkdownCodec : ISkillMarkdownCodec
{
    private const string Delimiter = "---";
    private static readonly string[] KnownKeys =
        ["name", "display-name", "description", "allowed-tools", "tags", "version"];

    /// <inheritdoc />
    public string Encode(SkillDefinition skill)
    {
        ArgumentNullException.ThrowIfNull(skill);

        var sb = new StringBuilder();
        sb.Append(Delimiter).Append('\n');
        sb.Append("name: ").Append(EncodeScalar(skill.Key)).Append('\n');
        if (!string.IsNullOrEmpty(skill.DisplayName))
        {
            sb.Append("display-name: ").Append(EncodeScalar(skill.DisplayName)).Append('\n');
        }

        sb.Append("description: ").Append(EncodeScalar(skill.Description)).Append('\n');

        if (skill.AllowedTools.Count > 0)
        {
            sb.Append("allowed-tools:\n");
            foreach (var tool in skill.AllowedTools)
            {
                sb.Append("  - ").Append(EncodeScalar(tool)).Append('\n');
            }
        }

        if (skill.Tags.Count > 0)
        {
            sb.Append("tags: [").Append(string.Join(", ", skill.Tags.Select(EncodeFlowItem))).Append("]\n");
        }

        sb.Append("version: ").Append(skill.Version).Append('\n');
        sb.Append(Delimiter).Append("\n\n");
        // The body is Markdown, not a scalar. Preserve its indentation and
        // trailing whitespace so exporting/importing a skill is lossless.
        sb.Append(skill.Instructions);
        return sb.ToString();
    }

    /// <inheritdoc />
    public SkillMarkdownDecodeResult Decode(string markdown)
    {
        ArgumentNullException.ThrowIfNull(markdown);

        var lines = markdown.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var index = 0;
        while (index < lines.Length && lines[index].Trim().Length == 0)
        {
            index++;
        }

        if (index >= lines.Length || lines[index].Trim() != Delimiter)
        {
            throw new SkillMarkdownFormatException(
                "SKILL.md must start with a YAML frontmatter block delimited by '---'.");
        }

        index++;
        var frontmatterStart = index;
        var closingIndex = -1;
        for (var i = frontmatterStart; i < lines.Length; i++)
        {
            if (lines[i].Trim() == Delimiter)
            {
                closingIndex = i;
                break;
            }
        }

        if (closingIndex < 0)
        {
            throw new SkillMarkdownFormatException(
                "SKILL.md frontmatter block is not closed with a second '---' line.");
        }

        var warnings = new List<string>();
        var fields = ParseFrontmatter(lines, frontmatterStart, closingIndex, warnings);

        if (!fields.TryGetValue("name", out var nameValue) || nameValue is not string name || string.IsNullOrWhiteSpace(name))
        {
            throw new SkillMarkdownFormatException("SKILL.md frontmatter is missing required field 'name'.");
        }

        if (!fields.TryGetValue("description", out var descriptionValue)
            || descriptionValue is not string description
            || string.IsNullOrWhiteSpace(description))
        {
            throw new SkillMarkdownFormatException("SKILL.md frontmatter is missing required field 'description'.");
        }

        var displayName = fields.TryGetValue("display-name", out var displayNameValue) && displayNameValue is string dn
            ? dn
            : name.Trim();

        var allowedTools = fields.TryGetValue("allowed-tools", out var toolsValue) && toolsValue is List<string> tools
            ? (IReadOnlyList<string>)tools
            : Array.Empty<string>();

        var tags = fields.TryGetValue("tags", out var tagsValue) && tagsValue is List<string> tagList
            ? (IReadOnlyList<string>)tagList
            : Array.Empty<string>();

        var version = 1;
        if (fields.TryGetValue("version", out var versionValue) && versionValue is string versionText)
        {
            if (!int.TryParse(versionText, out version) || version < 1)
            {
                warnings.Add($"Frontmatter 'version' value '{versionText}' is not a valid positive integer; defaulting to 1.");
                version = 1;
            }
        }

        var bodyLines = lines.Skip(closingIndex + 1).ToList();
        // The blank line immediately after the closing delimiter is
        // structural. Remove only that one line; all Markdown whitespace in
        // the actual body remains intact.
        if (bodyLines.Count > 0 && bodyLines[0].Length == 0)
        {
            bodyLines.RemoveAt(0);
        }

        var body = string.Join('\n', bodyLines);

        var skill = new SkillDefinition
        {
            TenantId = string.Empty,
            Key = name.Trim().ToLowerInvariant(),
            DisplayName = displayName,
            Description = description.Trim(),
            Instructions = body,
            AllowedTools = allowedTools,
            Tags = tags,
            Version = version,
            SourceFormat = SkillSourceFormat.ImportedMarkdown,
        };

        return new SkillMarkdownDecodeResult(skill, warnings);
    }

    private static Dictionary<string, object> ParseFrontmatter(
        string[] lines, int start, int end, List<string> warnings)
    {
        var fields = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        var i = start;
        while (i < end)
        {
            var line = lines[i];
            if (line.Trim().Length == 0)
            {
                i++;
                continue;
            }

            var colonIndex = line.IndexOf(':');
            if (colonIndex < 0)
            {
                i++;
                continue;
            }

            var key = line[..colonIndex].Trim().ToLowerInvariant();
            var rest = line[(colonIndex + 1)..].Trim();
            var known = Array.IndexOf(KnownKeys, key) >= 0;

            if (rest.Length == 0)
            {
                // Possible block list: consecutive indented "- item" lines.
                var items = new List<string>();
                var j = i + 1;
                while (j < end && lines[j].Length > 0 && char.IsWhiteSpace(lines[j][0]) && lines[j].TrimStart().StartsWith('-'))
                {
                    var itemText = lines[j].TrimStart().TrimStart('-').Trim();
                    items.Add(DecodeScalar(itemText));
                    j++;
                }

                if (known)
                {
                    fields[key] = items;
                }
                else
                {
                    warnings.Add($"Unknown frontmatter key '{key}' ignored.");
                }

                i = j;
                continue;
            }

            if (rest.StartsWith('[') && rest.EndsWith(']'))
            {
                var inner = rest[1..^1];
                var items = inner.Length == 0
                    ? []
                    : inner.Split(',').Select(item => DecodeScalar(item.Trim())).ToList();
                if (known)
                {
                    fields[key] = items;
                }
                else
                {
                    warnings.Add($"Unknown frontmatter key '{key}' ignored.");
                }
            }
            else if (known)
            {
                fields[key] = DecodeScalar(rest);
            }
            else
            {
                warnings.Add($"Unknown frontmatter key '{key}' ignored.");
            }

            i++;
        }

        return fields;
    }

    private static string DecodeScalar(string raw)
    {
        if (raw.Length >= 2 && raw[0] == '"' && raw[^1] == '"')
        {
            var value = raw[1..^1];
            var builder = new StringBuilder(value.Length);
            for (var i = 0; i < value.Length; i++)
            {
                if (value[i] != '\\' || i == value.Length - 1)
                {
                    builder.Append(value[i]);
                    continue;
                }

                builder.Append(value[++i] switch
                {
                    '"' => '"',
                    '\\' => '\\',
                    'n' => '\n',
                    'r' => '\r',
                    _ => value[i]
                });
            }

            return builder.ToString();
        }

        if (raw.Length >= 2 && raw[0] == '\'' && raw[^1] == '\'')
        {
            return raw[1..^1];
        }

        return raw;
    }

    private static string EncodeScalar(string value)
    {
        var needsQuoting = value.Length == 0
            || value.Contains('\n')
            || value.Contains('\r')
            || value.Contains(": ")
            || value.StartsWith('-')
            || value.StartsWith('[')
            || value.StartsWith('"')
            || value.StartsWith('\'')
            || value.StartsWith('#')
            || value != value.Trim();

        if (!needsQuoting)
        {
            return value;
        }

        var escaped = value
            .Replace("\\", "\\\\")
            .Replace("\"", "\\\"")
            .Replace("\r", "\\r")
            .Replace("\n", "\\n");
        return $"\"{escaped}\"";
    }

    private static string EncodeFlowItem(string value)
    {
        var needsQuoting = value.Contains(',') || value.Contains('[') || value.Contains(']') || value != value.Trim();
        return needsQuoting ? EncodeScalar(value) : value;
    }
}
