using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Lari.AI.Core.Memory.Graph;

namespace Lari.AI.Runtime.Memory.Graph.Extraction;

/// <summary>An entity as the model wrote it, before any check of the code.</summary>
public sealed record RawEntity(string Ref, string Name, string Type, string Quote, double Confidence);

/// <summary>A relation as the model wrote it, before any check of the code.</summary>
public sealed record RawRelation(
    string Source, string Type, string Target, string Quote, double Confidence, string Polarity, string Modality);

/// <summary>The parsed answer of the model and the number of items dropped because their type is outside the vocabulary.</summary>
public sealed record RawExtraction(
    IReadOnlyList<RawEntity> Entities, IReadOnlyList<RawRelation> Relations, int DroppedEntityType, int DroppedRelationType)
{
    /// <summary>
    /// How many entities and relations the model wrote beyond the caps (the answer was cut to the caps) when the parse was asked to
    /// tolerate that; 0 when the answer fit.
    /// </summary>
    public int Overflow { get; init; }

    /// <summary>The length of the longer of the two lists the model wrote, before any cut to the caps.</summary>
    public int Written { get; init; }

    /// <summary>The number of parts of the memory the answers come from (1 when the memory was read in one call).</summary>
    public int Parts { get; init; } = 1;
}

/// <summary>
/// The closed answer schema of the extraction call and its strict parser. The schema sent to the model and the checks of the parser
/// are generated from the same vocabulary. The parser accepts exactly one JSON document (one wrapping code fence is tolerated):
/// unknown fields, wrong types and wrong lengths are an invalid answer, with no salvage of text that is not JSON, and so are more items than
/// the caps unless the caller asks to tolerate that (the extractor does: it cuts the list and reads the memory in parts). An entity or relation whose type is outside the vocabulary is dropped and counted, not an invalid answer.
/// </summary>
public static class MemoryGraphAnswerSchema
{
    /// <summary>Version of the answer schema.</summary>
    public const int SchemaVersion = 1;
    /// <summary>Longest entity name, in characters, in an answer.</summary>
    public const int MaxNameLength = 120;
    /// <summary>Longest evidence quote, in characters, in an answer.</summary>
    public const int MaxQuoteLength = EvidenceLocator.MaximumQuoteLength;

    private static readonly Regex RefPattern = new("^e[0-9]{1,2}$", RegexOptions.Compiled);

    private static readonly string[] Polarities = ["affirmed", "negated"];
    private static readonly string[] Modalities = ["actual", "hypothetical", "planned"];

    /// <summary>The JSON Schema of the answer, for <c>ChatResponseFormat.ForJsonSchema</c>.</summary>
    public static JsonElement BuildSchema(MemoryGraphVocabulary vocabulary, int maxEntities, int maxRelations)
    {
        var schema = new JsonObject
        {
            ["type"] = "object",
            ["additionalProperties"] = false,
            ["required"] = new JsonArray("schemaVersion", "entities", "relations"),
            ["properties"] = new JsonObject
            {
                ["schemaVersion"] = new JsonObject { ["type"] = "integer", ["enum"] = new JsonArray(SchemaVersion) },
                ["entities"] = new JsonObject
                {
                    ["type"] = "array",
                    ["maxItems"] = maxEntities,
                    ["items"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["additionalProperties"] = false,
                        ["required"] = new JsonArray("ref", "name", "type", "quote", "confidence"),
                        ["properties"] = new JsonObject
                        {
                            ["ref"] = new JsonObject { ["type"] = "string", ["pattern"] = RefPattern.ToString() },
                            ["name"] = new JsonObject { ["type"] = "string", ["maxLength"] = MaxNameLength },
                            ["type"] = new JsonObject
                            {
                                ["type"] = "string",
                                ["enum"] = new JsonArray(vocabulary.EntityTypes.Select(type => (JsonNode)JsonValue.Create(type)!).ToArray())
                            },
                            ["quote"] = new JsonObject { ["type"] = "string", ["maxLength"] = MaxQuoteLength },
                            ["confidence"] = new JsonObject { ["type"] = "number", ["minimum"] = 0, ["maximum"] = 1 }
                        }
                    }
                },
                ["relations"] = new JsonObject
                {
                    ["type"] = "array",
                    ["maxItems"] = maxRelations,
                    ["items"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["additionalProperties"] = false,
                        ["required"] = new JsonArray("source", "type", "target", "quote", "confidence", "polarity", "modality"),
                        ["properties"] = new JsonObject
                        {
                            ["source"] = new JsonObject { ["type"] = "string" },
                            ["type"] = new JsonObject
                            {
                                ["type"] = "string",
                                ["enum"] = new JsonArray(vocabulary.RelationTypes.Select(type => (JsonNode)JsonValue.Create(type.Id)!).ToArray())
                            },
                            ["target"] = new JsonObject { ["type"] = "string", ["pattern"] = RefPattern.ToString() },
                            ["quote"] = new JsonObject { ["type"] = "string", ["maxLength"] = MaxQuoteLength },
                            ["confidence"] = new JsonObject { ["type"] = "number", ["minimum"] = 0, ["maximum"] = 1 },
                            ["polarity"] = new JsonObject
                            {
                                ["type"] = "string",
                                ["enum"] = new JsonArray(Polarities.Select(value => (JsonNode)JsonValue.Create(value)!).ToArray())
                            },
                            ["modality"] = new JsonObject
                            {
                                ["type"] = "string",
                                ["enum"] = new JsonArray(Modalities.Select(value => (JsonNode)JsonValue.Create(value)!).ToArray())
                            }
                        }
                    }
                }
            }
        };

        return JsonSerializer.SerializeToElement(schema);
    }

    /// <summary>The same schema as compact text, for the system message of a provider without structured output.</summary>
    public static string BuildSchemaText(MemoryGraphVocabulary vocabulary, int maxEntities, int maxRelations)
        => BuildSchema(vocabulary, maxEntities, maxRelations).GetRawText();

    /// <summary>
    /// Parses the answer. Throws <see cref="MemoryGraphExtractionException"/> with <see cref="MemoryGraphErrorCodes.InvalidAnswer"/>
    /// when it is not one valid document of the schema; the message never holds text of the answer.
    /// </summary>
    public static RawExtraction Parse(string? answer, MemoryGraphVocabulary vocabulary, int maxEntities, int maxRelations)
        => Parse(answer, vocabulary, maxEntities, maxRelations, tolerateOverflow: false);

    /// <summary>
    /// Parses the answer like <see cref="Parse(string?, MemoryGraphVocabulary, int, int)"/>; with <paramref name="tolerateOverflow"/> an
    /// answer that lists more entities or relations than the caps is cut to the first items of each list instead of refused (a model
    /// that wrote a longer list for a long memory has still written a valid document), and <see cref="RawExtraction.Overflow"/> tells
    /// how many items were cut so the caller can read the memory in parts.
    /// </summary>
    public static RawExtraction Parse(
        string? answer, MemoryGraphVocabulary vocabulary, int maxEntities, int maxRelations, bool tolerateOverflow)
    {
        var text = StripOneFence(answer);
        if (string.IsNullOrWhiteSpace(text))
        {
            throw Invalid("the answer is empty");
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(text);
        }
        catch (JsonException)
        {
            throw Invalid("the answer is not one JSON document");
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                throw Invalid("the answer is not an object");
            }

            OnlyProperties(root, "schemaVersion", "entities", "relations");
            if (!root.TryGetProperty("schemaVersion", out var version)
                || version.ValueKind != JsonValueKind.Number
                || !version.TryGetInt32(out var versionNumber)
                || versionNumber != SchemaVersion)
            {
                throw Invalid("schemaVersion is missing or unsupported");
            }

            var entities = new List<RawEntity>();
            var relations = new List<RawRelation>();
            var droppedEntityType = 0;
            var droppedRelationType = 0;

            var overflow = 0;
            var written = 0;
            foreach (var item in ReadArray(root, "entities", maxEntities, tolerateOverflow, ref overflow, ref written))
            {
                OnlyProperties(item, "ref", "name", "type", "quote", "confidence");
                var reference = ReadString(item, "ref", 4);
                if (!RefPattern.IsMatch(reference))
                {
                    throw Invalid("an entity ref is malformed");
                }

                var type = ReadString(item, "type", 32);
                var entity = new RawEntity(
                    reference, ReadString(item, "name", MaxNameLength), type, ReadString(item, "quote", MaxQuoteLength), ReadConfidence(item));
                if (!vocabulary.IsEntityType(type))
                {
                    droppedEntityType++;
                    continue;
                }

                if (entities.Any(existing => existing.Ref == entity.Ref))
                {
                    throw Invalid("an entity ref is used twice");
                }

                entities.Add(entity);
            }

            foreach (var item in ReadArray(root, "relations", maxRelations, tolerateOverflow, ref overflow, ref written))
            {
                OnlyProperties(item, "source", "type", "target", "quote", "confidence", "polarity", "modality");
                var type = ReadString(item, "type", 32);
                var polarity = ReadString(item, "polarity", 16);
                var modality = ReadString(item, "modality", 16);
                if (!Polarities.Contains(polarity) || !Modalities.Contains(modality))
                {
                    throw Invalid("polarity or modality is outside the closed lists");
                }

                var relation = new RawRelation(
                    ReadString(item, "source", 8), type, ReadString(item, "target", 8), ReadString(item, "quote", MaxQuoteLength),
                    ReadConfidence(item), polarity, modality);
                if (!vocabulary.TryGetRelation(type, out _))
                {
                    droppedRelationType++;
                    continue;
                }

                relations.Add(relation);
            }

            return new RawExtraction(entities, relations, droppedEntityType, droppedRelationType) { Overflow = overflow, Written = written };
        }
    }

    private static string StripOneFence(string? answer)
    {
        var text = (answer ?? string.Empty).Trim();
        if (!text.StartsWith("```", StringComparison.Ordinal) || !text.EndsWith("```", StringComparison.Ordinal) || text.Length < 6)
        {
            return text;
        }

        var inner = text[3..^3];
        var newline = inner.IndexOf('\n');
        if (newline >= 0 && inner[..newline].Trim().All(char.IsLetter))
        {
            inner = inner[(newline + 1)..];
        }

        return inner.Trim();
    }

    private static List<JsonElement> ReadArray(JsonElement root, string name, int maximum, bool tolerateOverflow, ref int overflow, ref int written)
    {
        if (!root.TryGetProperty(name, out var array) || array.ValueKind != JsonValueKind.Array)
        {
            throw Invalid($"{name} is missing or not an array");
        }

        var length = array.GetArrayLength();
        written = Math.Max(written, length);
        if (length > maximum)
        {
            if (!tolerateOverflow)
            {
                throw Invalid($"{name} has more items than the cap");
            }

            overflow += length - maximum;
        }

        var items = new List<JsonElement>(Math.Min(length, maximum));
        foreach (var item in array.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                throw Invalid($"an item of {name} is not an object");
            }

            if (items.Count < maximum)
            {
                items.Add(item);
            }
        }

        return items;
    }

    private static void OnlyProperties(JsonElement element, params string[] allowed)
    {
        foreach (var property in element.EnumerateObject())
        {
            if (!allowed.Contains(property.Name, StringComparer.Ordinal))
            {
                throw Invalid("an unknown field is present");
            }
        }
    }

    private static string ReadString(JsonElement element, string name, int maxLength)
    {
        if (!element.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String)
        {
            throw Invalid($"{name} is missing or not a string");
        }

        var text = value.GetString() ?? string.Empty;
        if (text.Length > maxLength)
        {
            throw Invalid($"{name} is too long");
        }

        return text;
    }

    private static double ReadConfidence(JsonElement element)
    {
        if (!element.TryGetProperty("confidence", out var value) || value.ValueKind != JsonValueKind.Number)
        {
            throw Invalid("confidence is missing or not a number");
        }

        var number = value.GetDouble();
        if (double.IsNaN(number) || number is < 0 or > 1)
        {
            throw Invalid("confidence is outside 0 to 1");
        }

        return number;
    }

    private static MemoryGraphExtractionException Invalid(string reason)
        => new(MemoryGraphErrorCodes.InvalidAnswer, string.Create(CultureInfo.InvariantCulture, $"Invalid extraction answer: {reason}."));
}
