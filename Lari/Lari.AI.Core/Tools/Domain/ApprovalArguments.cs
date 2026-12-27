using System.Text.Json;
using System.Text.Json.Nodes;

namespace Lari.AI.Core.Tools.Domain;

/// <summary>
/// The arguments of a tool call that waits for a human decision, prepared to be shown to the person who decides: the JSON object
/// the tool receives, with the values of sensitive-looking fields masked, credentials inside text replaced, every value cut to
/// <see cref="MaxValueLength"/> characters and the whole bounded to <see cref="MaxTotalLength"/> characters. It is only for a
/// caller already allowed to decide the call, and it is never logged.
/// </summary>
public static class ApprovalArguments
{
    /// <summary>Most characters of one string value that are kept.</summary>
    public const int MaxValueLength = 16 * 1024;

    /// <summary>Most characters of string values, over the whole object, that are kept.</summary>
    public const int MaxTotalLength = 64 * 1024;

    /// <summary>Deepest nesting that is kept; what is deeper is replaced by the truncation marker.</summary>
    public const int MaxDepth = 16;

    /// <summary>The text that ends a cut value, and replaces a value that did not fit at all.</summary>
    public const string TruncationMarker = "…[truncated]";

    /// <summary>
    /// Redacts and bounds <paramref name="argumentsJson"/>. Returns <c>null</c> when it is empty, not valid JSON or not an object:
    /// a document of another shape is not echoed.
    /// </summary>
    public static RedactedArguments? Redact(string? argumentsJson)
    {
        if (string.IsNullOrWhiteSpace(argumentsJson))
        {
            return null;
        }

        JsonNode? node;
        try
        {
            node = JsonNode.Parse(argumentsJson, documentOptions: new JsonDocumentOptions { MaxDepth = 256 });
        }
        catch (JsonException)
        {
            return null;
        }

        if (node is not JsonObject root)
        {
            return null;
        }

        var state = new State();
        var redacted = (JsonObject)Walk(root, string.Empty, 0, state)!;
        return new RedactedArguments(redacted, state.Fields.Count > 0, state.Fields);
    }

    private sealed class State
    {
        public int Remaining = MaxTotalLength;
        public List<string> Fields { get; } = [];
    }

    private static JsonNode? Walk(JsonNode? node, string path, int depth, State state)
    {
        switch (node)
        {
            case null:
                return null;
            case JsonObject obj:
                if (depth >= MaxDepth)
                {
                    return Cut(path, state);
                }

                var copy = new JsonObject();
                var pairedName = PairedNameIsSensitive(obj);
                foreach (var (name, value) in obj)
                {
                    var childPath = path.Length == 0 ? name : path + "." + name;
                    var mask = SensitiveText.IsSensitiveName(name) || (pairedName && ValueProperties.Contains(name));
                    copy[name] = mask ? JsonValue.Create(SensitiveText.Mask) : Walk(value, childPath, depth + 1, state);
                }

                return copy;
            case JsonArray array:
                if (depth >= MaxDepth)
                {
                    return Cut(path, state);
                }

                var items = new JsonArray();
                for (var index = 0; index < array.Count; index++)
                {
                    items.Add(Walk(array[index], $"{path}[{index}]", depth + 1, state));
                }

                return items;
            case JsonValue value when value.TryGetValue<string>(out var text):
                return JsonValue.Create(Bound(text, path, state));
            default:
                // Numbers, booleans: small, kept as they are.
                state.Remaining -= 8;
                return node.DeepClone();
        }
    }

    // {"name":"X-Api-Key","value":"..."}: header, environment variable and parameter lists carry the secret in a property whose own
    // name says nothing, so the value next to a name that is sensitive is masked.
    private static readonly HashSet<string> NameProperties = new(StringComparer.OrdinalIgnoreCase)
        { "name", "key", "header", "field", "variable", "param", "parameter" };

    private static readonly HashSet<string> ValueProperties = new(StringComparer.OrdinalIgnoreCase) { "value", "values", "val" };

    private static bool PairedNameIsSensitive(JsonObject obj)
    {
        foreach (var (name, value) in obj)
        {
            if (NameProperties.Contains(name)
                && value is JsonValue json
                && json.TryGetValue<string>(out var text)
                && SensitiveText.IsSensitiveName(text))
            {
                return true;
            }
        }

        return false;
    }

    private static JsonNode Cut(string path, State state)
    {
        state.Fields.Add(path.Length == 0 ? "$" : path);
        return JsonValue.Create(TruncationMarker)!;
    }

    private static string Bound(string text, string path, State state)
    {
        var redacted = SensitiveText.RedactSecrets(text);
        var allowed = Math.Min(MaxValueLength, Math.Max(state.Remaining, 0));
        if (redacted.Length <= allowed)
        {
            state.Remaining -= redacted.Length;
            return redacted;
        }

        state.Fields.Add(path.Length == 0 ? "$" : path);
        state.Remaining -= allowed;
        if (allowed == 0)
        {
            return TruncationMarker;
        }

        // The cut must not leave half a surrogate pair at the end.
        var length = char.IsHighSurrogate(redacted[allowed - 1]) ? allowed - 1 : allowed;
        return redacted[..length] + TruncationMarker;
    }
}

/// <summary>Arguments prepared for an approver (see <see cref="ApprovalArguments"/>).</summary>
/// <param name="Value">The redacted arguments object, in the shape the tool receives.</param>
/// <param name="Truncated">Whether any value was cut.</param>
/// <param name="TruncatedFields">The paths of the cut values (<c>sections[2].body</c>); empty when nothing was cut.</param>
public sealed record RedactedArguments(JsonObject Value, bool Truncated, IReadOnlyList<string> TruncatedFields);
