using System.Globalization;
using System.Text.Json;

namespace Lari.Samples.EventStreaming.Consumer;

/// <summary>
/// The few members of a run event a consumer needs, read from the JSON the run hub sends or from the JSON value of a
/// Kafka record. Reading them from JSON keeps this project free of any LARI package: a real consumer may deserialize
/// <c>AgentRunEvent</c> instead.
/// </summary>
/// <param name="Sequence">The event's position in its run (strictly increasing per run).</param>
/// <param name="Type">The event type name, for example <c>ToolCallRequested</c>, or its number when the JSON carries a number.</param>
/// <param name="EventId">The unique event id; consumers de-duplicate by it.</param>
/// <param name="RunId">The id of the run that published the event.</param>
/// <param name="TenantId">The tenant of the run.</param>
/// <param name="Message">The event's short text.</param>
/// <param name="DataJson">The raw JSON of the event's <c>Data</c> member, or null when it has none. Treat it as sensitive: it can carry tool arguments.</param>
public sealed record RunEventView(
    long Sequence, string Type, Guid EventId, Guid RunId, string TenantId, string Message, string? DataJson = null)
{
    /// <summary>The <c>toolCallId</c> inside <see cref="DataJson"/> (set on <c>ApprovalRequested</c>), or null.</summary>
    public string? ToolCallId
    {
        get
        {
            if (DataJson is null)
            {
                return null;
            }

            using var document = JsonDocument.Parse(DataJson);
            return Find(document.RootElement, "toolCallId").GetString();
        }
    }

    /// <summary>
    /// Reads an event from JSON. The hub sends camel-case members with string enums; the Kafka value is the plain
    /// serialization with Pascal-case members and a numeric type. Both shapes are accepted. A numeric type is mapped
    /// through <paramref name="typeNames"/> (indexed by the enum value) when one is supplied.
    /// </summary>
    public static RunEventView FromJson(JsonElement element, IReadOnlyList<string>? typeNames = null)
    {
        var type = Find(element, "type");
        string typeText;
        if (type.ValueKind == JsonValueKind.Number)
        {
            var number = type.GetInt32();
            typeText = typeNames is not null && number >= 0 && number < typeNames.Count
                ? typeNames[number]
                : number.ToString(CultureInfo.InvariantCulture);
        }
        else
        {
            typeText = type.GetString() ?? string.Empty;
        }

        var run = Find(element, "runId");
        var runText = run.ValueKind switch
        {
            JsonValueKind.String => run.GetString(),
            JsonValueKind.Object => Find(run, "value").GetString(),
            _ => null
        };
        var eventId = Find(element, "eventId");
        var sequence = Find(element, "sequence");
        var data = Find(element, "data");

        return new RunEventView(
            sequence.ValueKind == JsonValueKind.Number ? sequence.GetInt64() : 0,
            typeText,
            eventId.ValueKind == JsonValueKind.String ? Guid.Parse(eventId.GetString()!) : Guid.Empty,
            Guid.TryParse(runText, out var runGuid) ? runGuid : Guid.Empty,
            Find(element, "tenantId").GetString() ?? string.Empty,
            Find(element, "message").GetString() ?? string.Empty,
            data.ValueKind == JsonValueKind.Object ? data.GetRawText() : null);
    }

    private static JsonElement Find(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return default;
        }

        foreach (var property in element.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                return property.Value;
            }
        }

        return default;
    }
}
