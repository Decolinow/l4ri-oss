using System.Globalization;
using System.Text.Json;

namespace Lari.AI.Runtime.Tools.BuiltIn;

/// <summary>
/// Reads a score from result metadata. A result that made a round trip over a remote hop carries its numbers as JSON elements
/// (or strings) instead of <see cref="double"/>, and a plain <c>is double</c> test would silently drop the field.
/// </summary>
internal static class MetadataNumber
{
    public static bool TryGet(IDictionary<string, object> metadata, string key, out double value)
    {
        value = 0;
        return metadata.TryGetValue(key, out var raw) && TryConvert(raw, out value);
    }

    public static bool TryConvert(object? raw, out double value)
    {
        switch (raw)
        {
            case double d:
                value = d;
                break;
            case float f:
                value = f;
                break;
            case decimal m:
                value = (double)m;
                break;
            case int i:
                value = i;
                break;
            case long l:
                value = l;
                break;
            case JsonElement { ValueKind: JsonValueKind.Number } element when element.TryGetDouble(out var parsed):
                value = parsed;
                break;
            case JsonElement { ValueKind: JsonValueKind.String } element
                when double.TryParse(element.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var fromText):
                value = fromText;
                break;
            case string text when double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var fromString):
                value = fromString;
                break;
            default:
                value = 0;
                return false;
        }

        return double.IsFinite(value);
    }
}
