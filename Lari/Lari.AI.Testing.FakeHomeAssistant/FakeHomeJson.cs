using System.Globalization;
using System.Text.Json.Nodes;

namespace Lari.AI.Testing.FakeHomeAssistant;

/// <summary>The wire shapes of states: full objects and the compressed form of <c>subscribe_entities</c>.</summary>
internal static class FakeHomeJson
{
    public static JsonObject Context(string id) => new() { ["id"] = id, ["parent_id"] = null, ["user_id"] = null };

    public static JsonObject State(FakeHomeEntity entity) => new()
    {
        ["entity_id"] = entity.EntityId,
        ["state"] = entity.State,
        ["attributes"] = entity.Attributes.DeepClone(),
        ["last_changed"] = Iso(entity.LastChanged),
        ["last_reported"] = Iso(entity.LastUpdated),
        ["last_updated"] = Iso(entity.LastUpdated),
        ["context"] = Context(entity.ContextId)
    };

    public static JsonObject Compressed(FakeHomeEntity entity)
    {
        var state = new JsonObject
        {
            ["s"] = entity.State,
            ["a"] = entity.Attributes.DeepClone(),
            ["c"] = entity.ContextId,
            ["lc"] = Seconds(entity.LastChanged)
        };
        if (entity.LastUpdated != entity.LastChanged) state["lu"] = Seconds(entity.LastUpdated);
        return state;
    }

    public static JsonObject Diff(FakeHomeEntity before, FakeHomeEntity after)
    {
        var added = new JsonObject();
        if (before.State != after.State) added["s"] = after.State;
        if (before.LastChanged != after.LastChanged) added["lc"] = Seconds(after.LastChanged);
        else if (before.LastUpdated != after.LastUpdated) added["lu"] = Seconds(after.LastUpdated);
        if (before.ContextId != after.ContextId) added["c"] = after.ContextId;

        var attributes = new JsonObject();
        foreach (var (key, value) in after.Attributes)
        {
            if (!before.Attributes.TryGetPropertyValue(key, out var old) || !JsonNode.DeepEquals(old, value))
                attributes[key] = value?.DeepClone();
        }

        if (attributes.Count > 0) added["a"] = attributes;
        var diff = new JsonObject { ["+"] = added };
        var removed = before.Attributes.Select(pair => pair.Key).Where(key => !after.Attributes.ContainsKey(key)).ToArray();
        if (removed.Length > 0)
            diff["-"] = new JsonObject { ["a"] = new JsonArray([.. removed.Select(key => (JsonNode?)JsonValue.Create(key))]) };
        return diff;
    }

    private static string Iso(DateTimeOffset value) => value.ToString("yyyy-MM-dd'T'HH:mm:ss.ffffffzzz", CultureInfo.InvariantCulture);

    private static double Seconds(DateTimeOffset value) => value.ToUnixTimeMilliseconds() / 1000d;
}
