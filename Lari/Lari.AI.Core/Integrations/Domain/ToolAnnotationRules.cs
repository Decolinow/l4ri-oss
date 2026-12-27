using System.Text.Json;
using System.Text.RegularExpressions;

namespace Lari.AI.Core.Integrations.Domain;

/// <summary>
/// Rules for the admin-set activity label (<c>Annotation</c>) of a managed API or MCP tool: trimmed, at most
/// <see cref="MaxLength"/> characters, and <c>${name}</c> placeholders.
/// </summary>
public static partial class ToolAnnotationRules
{
    /// <summary>Longest annotation, in characters.</summary>
    public const int MaxLength = 200;

    [GeneratedRegex(@"\$\{([^}]*)\}")]
    private static partial Regex PlaceholderPattern();

    [GeneratedRegex(@"\$\{([\w.-]+)\}\$?|\{\{([\w.-]+)\}\}")]
    private static partial Regex RenderPattern();

    /// <summary>
    /// Renders the label of a tool call from its JSON <paramref name="arguments"/>, with the same rules as the chat screen
    /// (<c>${name}</c> or <c>{{name}}</c>, dotted names read inside objects, an array of scalars is joined with ", ").
    /// Returns <c>null</c> when the label is blank or a placeholder has no usable value (missing, null, empty, or an
    /// object): a half-filled label such as "Searching the knowledge base for" is worse than none, so the caller falls
    /// back to the tool name. The result is single-line, has control characters removed and is capped at
    /// <see cref="MaxLength"/> characters.
    /// </summary>
    public static string? Render(string? annotation, object? arguments)
    {
        var template = Normalize(annotation);
        if (template is null)
        {
            return null;
        }

        JsonElement root = default;
        var hasArguments = false;
        if (arguments is not null)
        {
            try
            {
                root = arguments is JsonElement element ? element : JsonSerializer.SerializeToElement(arguments);
                hasArguments = true;
            }
            catch (Exception exception) when (exception is NotSupportedException or JsonException or InvalidOperationException)
            {
                hasArguments = false;
            }
        }

        var unresolved = false;
        var rendered = RenderPattern().Replace(template, match =>
        {
            var name = match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value;
            var text = hasArguments ? ScalarText(Lookup(root, name)) : null;
            if (string.IsNullOrWhiteSpace(text))
            {
                unresolved = true;
                return string.Empty;
            }

            return text;
        });
        if (unresolved)
        {
            return null;
        }

        var clean = string.Join(' ', Lari.AI.Core.Tools.Domain.SensitiveText.StripControlCharacters(rendered)
            ?.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries) ?? []);
        if (clean.Length == 0)
        {
            return null;
        }

        return clean.Length > MaxLength ? clean[..(MaxLength - 1)] + "…" : clean;
    }

    private static JsonElement? Lookup(JsonElement root, string path)
    {
        var current = root;
        foreach (var key in path.Split('.'))
        {
            if (current.ValueKind == JsonValueKind.Array && key == "count")
            {
                // The number of items of an array argument, for a label such as "Analyzing images (3)".
                return JsonSerializer.SerializeToElement(current.GetArrayLength());
            }

            if (current.ValueKind != JsonValueKind.Object || !current.TryGetProperty(key, out current))
            {
                return null;
            }
        }

        return current;
    }

    private static string? ScalarText(JsonElement? value)
        => value is not { } element
            ? null
            : element.ValueKind switch
            {
                JsonValueKind.String => element.GetString(),
                JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => element.GetRawText(),
                JsonValueKind.Array => string.Join(", ", element.EnumerateArray()
                    .Where(item => item.ValueKind is JsonValueKind.String or JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False)
                    .Select(item => item.ValueKind == JsonValueKind.String ? item.GetString() : item.GetRawText())),
                _ => null,
            };

    /// <summary>Trims the label; blank becomes <c>null</c> (none set).</summary>
    public static string? Normalize(string? annotation)
        => string.IsNullOrWhiteSpace(annotation) ? null : annotation.Trim();

    /// <summary>The placeholder names used by the label, verbatim and in order of appearance (the chat looks arguments up by exact name).</summary>
    public static IReadOnlyList<string> PlaceholderNames(string? annotation)
        => string.IsNullOrEmpty(annotation)
            ? []
            : PlaceholderPattern().Matches(annotation).Select(match => match.Groups[1].Value).ToArray();

    /// <summary>
    /// Returns the normalized label, or throws <see cref="ArgumentException"/> when it is too long or, when
    /// <paramref name="parameterNames"/> is given, references a parameter that does not exist. MCP tools pass
    /// <c>null</c>: their parameters come from the server's schema and are not checked.
    /// </summary>
    public static string? Validate(string? annotation, IEnumerable<string>? parameterNames)
    {
        var normalized = Normalize(annotation);
        if (normalized is null)
        {
            return null;
        }

        if (normalized.Length > MaxLength)
        {
            throw new ArgumentException($"The activity label cannot be longer than {MaxLength} characters.");
        }

        if (parameterNames is not null)
        {
            var known = parameterNames.ToHashSet(StringComparer.Ordinal);
            // A dotted name (`${filter.id}`) reads inside an object argument, so only its first segment must be a parameter.
            var unknown = PlaceholderNames(normalized)
                .FirstOrDefault(name => !known.Contains(name.Split('.')[0]));
            if (unknown is not null)
            {
                throw new ArgumentException(
                    $"The activity label references '${{{unknown}}}', which is not a parameter of the tool.");
            }
        }

        return normalized;
    }
}
