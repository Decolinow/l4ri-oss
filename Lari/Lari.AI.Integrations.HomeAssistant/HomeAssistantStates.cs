using System.Text.Json;
using System.Text.RegularExpressions;
using Lari.AI.Core.Home.Domain;

namespace Lari.AI.Integrations.HomeAssistant;

/// <summary>
/// The states and registry of one home, in memory. Everything received is kept as it came and cleaned when it is read. Not
/// thread safe: the session locks around it.
/// </summary>
internal sealed partial class HomeAssistantStates
{
    private const int StateMaxLength = 255;
    private const int UnitMaxLength = 16;

    private sealed record Raw(string State, Dictionary<string, JsonElement> Attributes, DateTimeOffset? ChangedAt);

    private readonly Dictionary<string, Raw> _states = new(StringComparer.Ordinal);
    private Dictionary<string, (string? Name, string? Area, string? Device)> _registry = new(StringComparer.Ordinal);
    private Dictionary<string, string> _areas = new(StringComparer.Ordinal);
    private Dictionary<string, string> _deviceAreas = new(StringComparer.Ordinal);

    public int Count => _states.Count;

    public IEnumerable<string> EntityIds => _states.Keys;

    public static bool IsEntityId(string entityId) => EntityId().IsMatch(entityId);

    public void SetRegistry(JsonElement result)
    {
        var registry = new Dictionary<string, (string?, string?, string?)>(StringComparer.Ordinal);
        if (result.ValueKind == JsonValueKind.Object && result.TryGetProperty("entities", out var entities))
        {
            foreach (var entry in entities.EnumerateArray())
            {
                if (Text(entry, "ei") is { } id) registry[id] = (Text(entry, "en"), Text(entry, "ai"), Text(entry, "di"));
            }
        }

        _registry = registry;
    }

    public void SetAreas(JsonElement result) => _areas = Map(result, "area_id", "name");

    public void SetDevices(JsonElement result) => _deviceAreas = Map(result, "id", "area_id");

    /// <summary>
    /// Applies one event of <c>subscribe_entities</c> and returns the ids that changed. A snapshot is the first event of a
    /// subscription: it replaces everything known.
    /// </summary>
    public IReadOnlyList<string> Apply(JsonElement change, bool snapshot)
    {
        var changed = new List<string>();
        var before = snapshot ? new Dictionary<string, Raw>(_states, StringComparer.Ordinal) : null;
        if (snapshot) _states.Clear();

        if (change.TryGetProperty("a", out var added))
        {
            foreach (var entry in added.EnumerateObject())
            {
                if (!IsEntityId(entry.Name)) continue;
                var raw = new Raw(Text(entry.Value, "s") ?? string.Empty, Attributes(entry.Value), Time(entry.Value, "lc"));
                _states[entry.Name] = raw;
                if (before is null || !before.TryGetValue(entry.Name, out var old) || !Same(old, raw)) changed.Add(entry.Name);
            }
        }

        if (before is not null) changed.AddRange(before.Keys.Where(id => !_states.ContainsKey(id)));

        if (change.TryGetProperty("c", out var diffs))
        {
            foreach (var entry in diffs.EnumerateObject())
            {
                if (!_states.TryGetValue(entry.Name, out var raw)) continue;
                var attributes = new Dictionary<string, JsonElement>(raw.Attributes, StringComparer.Ordinal);
                var state = raw.State;
                var at = raw.ChangedAt;
                if (entry.Value.TryGetProperty("+", out var plus))
                {
                    state = Text(plus, "s") ?? state;
                    at = Time(plus, "lc") ?? at;
                    foreach (var (key, value) in Attributes(plus)) attributes[key] = value;
                }

                if (entry.Value.TryGetProperty("-", out var minus) && minus.TryGetProperty("a", out var removed))
                {
                    foreach (var key in removed.EnumerateArray()) attributes.Remove(key.GetString() ?? string.Empty);
                }

                _states[entry.Name] = new Raw(state, attributes, at);
                changed.Add(entry.Name);
            }
        }

        if (change.TryGetProperty("r", out var gone))
        {
            foreach (var id in gone.EnumerateArray())
            {
                if (id.GetString() is { } entityId && _states.Remove(entityId)) changed.Add(entityId);
            }
        }

        return changed;
    }

    public HomeEntity? Find(string entityId, int nameMaxLength)
    {
        if (!_states.TryGetValue(entityId, out var raw)) return null;
        var registry = _registry.GetValueOrDefault(entityId);
        var original = AttributeText(raw, "friendly_name") ?? registry.Name;
        var suspicious = HomeNameCleaner.IsSuspicious(original);
        var name = suspicious ? string.Empty : HomeNameCleaner.Clean(original, nameMaxLength);
        if (name.Length == 0) name = entityId;

        var areaId = registry.Area ?? (registry.Device is { } device ? _deviceAreas.GetValueOrDefault(device) : null);
        string? area = null;
        if (areaId is not null)
        {
            var text = _areas.GetValueOrDefault(areaId) ?? areaId;
            area = HomeNameCleaner.Clean(HomeNameCleaner.IsSuspicious(text) ? areaId : text, nameMaxLength);
        }

        var attributes = raw.Attributes.ToDictionary(pair => pair.Key, pair => Value(pair.Value), StringComparer.Ordinal);
        // The raw name must not travel beside the cleaned one.
        if (attributes.ContainsKey("friendly_name")) attributes["friendly_name"] = name;
        // The unit is shown beside the value, so it is cleaned like any other text of the home.
        if (attributes.GetValueOrDefault("unit_of_measurement") is string unit)
            attributes["unit_of_measurement"] = HomeNameCleaner.IsSuspicious(unit) ? null : HomeNameCleaner.Clean(unit, UnitMaxLength);

        return new HomeEntity(entityId, name, HomeNameCleaner.Clean(raw.State, StateMaxLength))
        {
            Area = area,
            DeviceClass = AttributeText(raw, "device_class"),
            HasSuspiciousName = suspicious,
            ChangedAt = raw.ChangedAt,
            Attributes = attributes
        };
    }

    private static string? AttributeText(Raw raw, string key)
        => raw.Attributes.TryGetValue(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool Same(Raw left, Raw right)
        => left.State == right.State && left.Attributes.Count == right.Attributes.Count
           && left.Attributes.All(pair => right.Attributes.TryGetValue(pair.Key, out var other) && pair.Value.GetRawText() == other.GetRawText());

    private static Dictionary<string, JsonElement> Attributes(JsonElement state)
    {
        var attributes = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        if (state.TryGetProperty("a", out var values) && values.ValueKind == JsonValueKind.Object)
        {
            foreach (var value in values.EnumerateObject()) attributes[value.Name] = value.Value.Clone();
        }

        return attributes;
    }

    private static object? Value(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.String => element.GetString(),
        JsonValueKind.Number => element.TryGetInt64(out var whole) ? whole : (object)element.GetDouble(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Array => element.EnumerateArray().Select(Value).ToList(),
        JsonValueKind.Object => element.EnumerateObject().ToDictionary(item => item.Name, item => Value(item.Value), StringComparer.Ordinal),
        _ => null
    };

    private static string? Text(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static DateTimeOffset? Time(JsonElement element, string name)
        => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number
            ? DateTimeOffset.UnixEpoch.AddSeconds(value.GetDouble())
            : null;

    private static Dictionary<string, string> Map(JsonElement result, string key, string value)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        if (result.ValueKind == JsonValueKind.Array)
        {
            foreach (var entry in result.EnumerateArray())
            {
                if (Text(entry, key) is { } id && Text(entry, value) is { } text) map[id] = text;
            }
        }

        return map;
    }

    [GeneratedRegex(@"^[a-z0-9_]{1,64}\.[a-z0-9_]{1,128}\z")]
    private static partial Regex EntityId();
}
