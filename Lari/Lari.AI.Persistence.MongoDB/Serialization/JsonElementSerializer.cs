using MongoDB.Bson;
using MongoDB.Bson.IO;
using MongoDB.Bson.Serialization;
using MongoDB.Bson.Serialization.Serializers;
using System.Text.Json;

namespace Lari.AI.Persistence.MongoDB.Serialization;

/// <summary>
/// BSON serializer for <see cref="JsonElement"/>, registered by <see cref="LariMongoSerialization"/>. A JSON object is stored as a BSON
/// document, an array as a BSON array, a string as a BSON string, a number as int32, int64 or double (the first that fits), and
/// <c>true</c>, <c>false</c> and <c>null</c> as their BSON equivalents. Values are read back as relaxed extended JSON so a stored number is a
/// plain JSON number again.
/// </summary>
public sealed class JsonElementSerializer : SerializerBase<JsonElement>
{
    /// <summary>Writes <paramref name="value"/> as the BSON value that corresponds to its JSON kind; an undefined element is written as BSON null.</summary>
    /// <param name="context">The serialization context that provides the BSON writer.</param>
    /// <param name="args">The serialization arguments (not used).</param>
    /// <param name="value">The JSON element to write.</param>
    public override void Serialize(BsonSerializationContext context, BsonSerializationArgs args, JsonElement value)
    {
        var bsonValue = ConvertToBsonValue(value);
        BsonSerializer.Serialize(context.Writer, bsonValue);
    }

    private static BsonValue ConvertToBsonValue(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                return BsonDocument.Parse(element.GetRawText());
            case JsonValueKind.Array:
                var array = new BsonArray();
                foreach (var item in element.EnumerateArray())
                {
                    array.Add(ConvertToBsonValue(item));
                }
                return array;
            case JsonValueKind.String:
                return new BsonString(element.GetString());
            case JsonValueKind.Number:
                if (element.TryGetInt32(out var intValue)) return new BsonInt32(intValue);
                if (element.TryGetInt64(out var longValue)) return new BsonInt64(longValue);
                return new BsonDouble(element.GetDouble());
            case JsonValueKind.True:
                return BsonBoolean.True;
            case JsonValueKind.False:
                return BsonBoolean.False;
            case JsonValueKind.Null:
                return BsonNull.Value;
            default:
                return BsonNull.Value;
        }
    }

    /// <summary>Reads the next BSON value and returns it as a detached <see cref="JsonElement"/> built from its relaxed extended JSON text.</summary>
    /// <param name="context">The deserialization context that provides the BSON reader.</param>
    /// <param name="args">The deserialization arguments (not used).</param>
    /// <returns>The JSON element; it stays valid after the reader moves on because it is cloned.</returns>
    public override JsonElement Deserialize(BsonDeserializationContext context, BsonDeserializationArgs args)
    {
        var bsonValue = BsonSerializer.Deserialize<BsonValue>(context.Reader);
        // Relaxed, not canonical: a stored number must read back as a plain JSON number. The canonical form wraps every number in a
        // type object ({"$numberInt":"1"}), which changed the arguments of a replayed tool call, so every later request of the
        // conversation no longer started with the bytes the earlier ones sent and the provider's prompt cache missed.
        var jsonText = bsonValue.ToJson(new JsonWriterSettings { OutputMode = JsonOutputMode.RelaxedExtendedJson });
        using var doc = JsonDocument.Parse(jsonText);
        return doc.RootElement.Clone();
    }
}
