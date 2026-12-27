using Lari.AI.Core.Billing.Domain;
using MongoDB.Bson;
using MongoDB.Bson.IO;
using MongoDB.Bson.Serialization;
using MongoDB.Bson.Serialization.Serializers;

namespace Lari.AI.Persistence.MongoDB.Serialization;

/// <summary>
/// Stores <c>ChatSession.ModelUsage</c> with field names that are safe inside an update path: a model id such as <c>vendor-1.5</c> would
/// otherwise be read by the server as two nested fields. <c>%</c>, <c>.</c> and <c>$</c> are percent-encoded (<see cref="FieldName"/>).
/// Reading also restores documents written before the encoding existed, where each dot of a key became one level of nesting with the
/// entry at the bottom; entries that end up under the same key are added together.
/// </summary>
internal sealed class ModelUsageMapSerializer : SerializerBase<Dictionary<string, ModelUsage>>
{
    private static readonly string[] EntryElements =
    [
        nameof(ModelUsage.Provider), nameof(ModelUsage.ModelId), nameof(ModelUsage.Tokens), nameof(ModelUsage.Cost),
        nameof(ModelUsage.UnpricedCalls)
    ];

    /// <summary>The stored field name of a dictionary key.</summary>
    public static string FieldName(string key)
        => key.Replace("%", "%25", StringComparison.Ordinal)
            .Replace(".", "%2E", StringComparison.Ordinal)
            .Replace("$", "%24", StringComparison.Ordinal);

    // "%25" last, so an encoded "%2E" in the original key is not decoded twice.
    private static string Key(string fieldName)
        => fieldName.Replace("%2E", ".", StringComparison.Ordinal)
            .Replace("%24", "$", StringComparison.Ordinal)
            .Replace("%25", "%", StringComparison.Ordinal);

    public override void Serialize(BsonSerializationContext context, BsonSerializationArgs args, Dictionary<string, ModelUsage> value)
    {
        if (value is null)
        {
            context.Writer.WriteNull();
            return;
        }

        var entrySerializer = BsonSerializer.LookupSerializer<ModelUsage>();
        context.Writer.WriteStartDocument();
        foreach (var (key, usage) in value)
        {
            context.Writer.WriteName(FieldName(key));
            entrySerializer.Serialize(context, usage);
        }

        context.Writer.WriteEndDocument();
    }

    public override Dictionary<string, ModelUsage> Deserialize(BsonDeserializationContext context, BsonDeserializationArgs args)
    {
        if (context.Reader.GetCurrentBsonType() == BsonType.Null)
        {
            context.Reader.ReadNull();
            return new Dictionary<string, ModelUsage>();
        }

        var result = new Dictionary<string, ModelUsage>();
        foreach (var element in BsonDocumentSerializer.Instance.Deserialize(context))
        {
            Collect(result, element.Name, element.Value);
        }

        return result;
    }

    private static void Collect(Dictionary<string, ModelUsage> result, string path, BsonValue value)
    {
        if (value is not BsonDocument document)
        {
            return;
        }

        if (EntryElements.Any(document.Contains))
        {
            var key = Key(path);
            var usage = BsonSerializer.Deserialize<ModelUsage>(document);
            if (usage.Tokens is null)
            {
                usage = usage with { Tokens = new TokenUsage(0, 0, 0, 0) };
            }

            result[key] = result.TryGetValue(key, out var existing) ? existing + usage : usage;
        }

        // Anything else that is a document is a level an unencoded dot created.
        foreach (var child in document.Where(child => !EntryElements.Contains(child.Name)))
        {
            Collect(result, $"{path}.{child.Name}", child.Value);
        }
    }
}
