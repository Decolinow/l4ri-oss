using System.Text.Json;
using System.Text.Json.Serialization;
using Lari.AI.Core.Runs.Domain;

namespace Lari.AI.Api.Serialization;

/// <summary>
/// Keeps run identifiers stable at the HTTP/SignalR boundary. AgentRunId is a
/// domain wrapper around Guid, but clients consume runId/rootRunId/sourceRunId
/// as strings. Serializing the wrapper as an object ({ value: ... }) makes the
/// live chat discard otherwise valid events while correlating them to a run.
/// </summary>
public sealed class AgentRunIdJsonConverter : JsonConverter<AgentRunId>
{
    /// <summary>
    /// Reads a run id from a GUID string, or from an object <c>{ "value": "&lt;guid&gt;" }</c> (the shape the wrapper had before this converter, kept for old payloads).
    /// </summary>
    /// <exception cref="JsonException">The token is neither a GUID string nor such an object.</exception>
    public override AgentRunId Read(
        ref Utf8JsonReader reader,
        Type typeToConvert,
        JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String
            && Guid.TryParse(reader.GetString(), out var stringValue))
        {
            return new AgentRunId(stringValue);
        }

        if (reader.TokenType == JsonTokenType.StartObject)
        {
            using var document = JsonDocument.ParseValue(ref reader);
            if (document.RootElement.TryGetProperty("value", out var value)
                && value.ValueKind == JsonValueKind.String
                && Guid.TryParse(value.GetString(), out var objectValue))
            {
                return new AgentRunId(objectValue);
            }
        }

        throw new JsonException("AgentRunId must be a GUID string.");
    }

    /// <summary>Writes the run id as a plain GUID string.</summary>
    public override void Write(
        Utf8JsonWriter writer,
        AgentRunId value,
        JsonSerializerOptions options)
        => writer.WriteStringValue(value.Value);
}
