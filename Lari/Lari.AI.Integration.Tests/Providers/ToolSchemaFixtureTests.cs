using Amazon.BedrockRuntime.Model;
using Amazon.Runtime.Documents;
using Google.Cloud.AIPlatform.V1;
using Google.Protobuf.WellKnownTypes;
using Lari.AI.Providers.Amazon.Chat;
using Lari.AI.Providers.Google.Chat;
using Microsoft.Extensions.AI;
using System.Globalization;
using System.Text.Json;
using Xunit;
using ProtobufValue = Google.Protobuf.WellKnownTypes.Value;

namespace Lari.AI.Integration.Tests.Providers;

/// <summary>
/// Fixture tests: the tool JSON schema produced by the runtime's
/// AIFunction must survive translation to Bedrock Converse (B2), Vertex AI OpenApi
/// and OpenAI-compatible (OpenRouter) payloads without losing structure.
/// </summary>
public sealed class ToolSchemaFixtureTests
{
    private const string SchemaJson = """
    {
      "type": "object",
      "description": "Look up orders for a customer.",
      "properties": {
        "customerId": { "type": "string", "description": "Customer identifier" },
        "limit": { "type": "integer", "description": "Maximum items", "default": 5 },
        "unit": { "type": "string", "enum": ["celsius", "fahrenheit"] },
        "tags": { "type": "array", "items": { "type": "string" } },
        "coords": {
          "type": "object",
          "description": "Location",
          "properties": {
            "lat": { "type": "number" },
            "lng": { "type": "number" }
          }
        }
      },
      "required": ["customerId"]
    }
    """;

    [Fact]
    public void Bedrock_BuildToolConfig_PreservesJsonSchemaStructure()
    {
        var options = new ChatOptions { Tools = [RichFunction()] };

        var config = BedrockChatClient.BuildToolConfig(options);

        Assert.NotNull(config);
        var tool = config!.Tools[0];
        Assert.Equal("lookup_orders", tool.ToolSpec.Name);
        Assert.Equal("Look up orders for a customer.", tool.ToolSpec.Description);

        var json = tool.ToolSpec.InputSchema.Json;
        Assert.Equal(DocumentType.Dictionary, json.Type);
        var root = json.AsDictionary();
        Assert.Equal("object", root["type"].AsString());

        var properties = root["properties"].AsDictionary();
        Assert.Equal("string", properties["customerId"].AsDictionary()["type"].AsString());
        Assert.Equal(5, properties["limit"].AsDictionary()["default"].AsInt());
        Assert.Contains(properties["unit"].AsDictionary()["enum"].AsList(), e => e.AsString() == "celsius");
        Assert.Equal("string", properties["tags"].AsDictionary()["items"].AsDictionary()["type"].AsString());
        Assert.Equal(
            "number",
            properties["coords"].AsDictionary()["properties"].AsDictionary()["lat"].AsDictionary()["type"].AsString());
        Assert.Equal("customerId", root["required"].AsList()[0].AsString());
    }

    [Fact]
    public void Vertex_BuildParametersJsonSchema_PreservesJsonSchemaStructure()
    {
        var schema = VertexAIChatClient.BuildParametersJsonSchema(RichFunction())!;

        var root = schema.StructValue.Fields;
        Assert.Equal("object", root["type"].StringValue);
        Assert.Equal("Look up orders for a customer.", root["description"].StringValue);
        var properties = root["properties"].StructValue.Fields;
        Assert.Equal("string", properties["customerId"].StructValue.Fields["type"].StringValue);
        Assert.Equal(5, properties["limit"].StructValue.Fields["default"].NumberValue);
        Assert.Equal(new[] { "celsius", "fahrenheit" }, properties["unit"].StructValue.Fields["enum"].ListValue.Values.Select(v => v.StringValue));
        Assert.Equal("string", properties["tags"].StructValue.Fields["items"].StructValue.Fields["type"].StringValue);
        Assert.Equal("number", properties["coords"].StructValue.Fields["properties"].StructValue.Fields["lat"].StructValue.Fields["type"].StringValue);
        Assert.Equal(new[] { "customerId" }, root["required"].ListValue.Values.Select(v => v.StringValue));
    }

    private const string ComplexSchemaJson = """
    {
      "type": "object",
      "properties": {
        "nickname": { "type": ["string", "null"] },
        "kind": { "type": "string", "enum": ["a", "b"] },
        "home": { "$ref": "#/$defs/Place" },
        "stops": { "type": "array", "items": { "type": "object", "properties": { "name": { "type": "string" }, "eta": { "type": ["integer", "null"] } }, "required": ["name"] } },
        "mode": { "const": "walk" },
        "either": { "oneOf": [ { "type": "string" }, { "type": "number" } ] }
      },
      "required": ["kind"],
      "$defs": { "Place": { "type": "object", "properties": { "city": { "type": "string" } } } }
    }
    """;

    [Fact]
    public void Bedrock_AndVertex_KeepNullableRefOneOfConstAndNestedObjects_Identically()
    {
        var function = new StaticSchemaFunction("plan", "Plan a trip.", JsonDocument.Parse(ComplexSchemaJson).RootElement);

        var bedrock = CanonString(CanonicalDocument(BedrockChatClient.BuildToolConfig(new ChatOptions { Tools = [function] })!.Tools[0].ToolSpec.InputSchema.Json));
        var vertex = CanonString(CanonValue(VertexAIChatClient.BuildParametersJsonSchema(function)!));
        var original = CanonString(CanonValue(ProtobufValue.Parser.ParseJson(ComplexSchemaJson)));

        Assert.Equal(original, bedrock);
        Assert.Equal(original, vertex);
        Assert.Contains("\"type\":[\"string\",\"null\"]", vertex);
        Assert.Contains("\"$ref\":\"#/$defs/Place\"", vertex);
        Assert.Contains("\"const\":\"walk\"", vertex);
    }

    [Fact]
    public void BedrockAndVertex_ProduceEquivalentSchemas_ForTheSameFunction()
    {
        var bedrockOptions = new ChatOptions { Tools = [RichFunction()] };
        var bedrockJson = BedrockChatClient.BuildToolConfig(bedrockOptions)!
            .Tools[0].ToolSpec.InputSchema.Json;
        var vertexSchema = VertexAIChatClient.BuildParametersJsonSchema(RichFunction())!;

        var bedrockCanonical = CanonString(CanonicalDocument(bedrockJson));
        var vertexCanonical = CanonString(CanonValue(vertexSchema));

        Assert.Equal(bedrockCanonical, vertexCanonical);
    }

    [Fact]
    public void Bedrock_BuildToolChoice_RequiredChatToolMode_MapsToSpecificTool()
    {
        var choice = BedrockChatClient.BuildToolChoice(new RequiredChatToolMode("get_weather"));

        Assert.NotNull(choice);
        Assert.Equal("get_weather", choice!.Tool.Name);
    }

    [Fact]
    public void Bedrock_BuildToolConfig_NoneChatToolMode_SendsNoTools()
    {
        var options = new ChatOptions
        {
            Tools = [RichFunction()],
            ToolMode = new NoneChatToolMode()
        };

        Assert.Null(BedrockChatClient.BuildToolConfig(options));
    }

    [Fact]
    public void Vertex_ApplyToolConfig_RequiredChatToolMode_MapsToAnyWithAllowedFunction()
    {
        var request = new GenerateContentRequest();

        VertexAIChatClient.ApplyToolConfig(request, new ChatOptions
        {
            ToolMode = new RequiredChatToolMode("get_weather")
        });

        Assert.NotNull(request.ToolConfig);
        Assert.Equal(
            FunctionCallingConfig.Types.Mode.Any,
            request.ToolConfig!.FunctionCallingConfig.Mode);
        Assert.Equal(new[] { "get_weather" }, request.ToolConfig.FunctionCallingConfig.AllowedFunctionNames);
    }

    [Fact]
    public void Vertex_ApplyToolConfig_NoneChatToolMode_MapsToModeNone()
    {
        var request = new GenerateContentRequest();

        VertexAIChatClient.ApplyToolConfig(request, new ChatOptions
        {
            ToolMode = new NoneChatToolMode()
        });

        Assert.NotNull(request.ToolConfig);
        Assert.Equal(
            FunctionCallingConfig.Types.Mode.None,
            request.ToolConfig!.FunctionCallingConfig.Mode);
    }

    [Fact]
    public void Vertex_ToProtobufValue_RecursesNestedContainers()
    {
        var arguments = new Dictionary<string, object?>
        {
            ["name"] = "order",
            ["count"] = 3,
            ["ratio"] = 0.5,
            ["nested"] = new Dictionary<string, object?> { ["ok"] = true },
            ["items"] = new List<object?> { "a", 2 }
        };

        var value = VertexAIChatClient.ToProtobufValue(arguments);

        Assert.Equal(ProtobufValue.KindOneofCase.StructValue, value.KindCase);
        Assert.Equal("order", value.StructValue.Fields["name"].StringValue);
        Assert.Equal(3, value.StructValue.Fields["count"].NumberValue);
        Assert.Equal(0.5, value.StructValue.Fields["ratio"].NumberValue);
        Assert.True(value.StructValue.Fields["nested"].StructValue.Fields["ok"].BoolValue);
        Assert.Equal("a", value.StructValue.Fields["items"].ListValue.Values[0].StringValue);
        Assert.Equal(2, value.StructValue.Fields["items"].ListValue.Values[1].NumberValue);
    }

    [Fact]
    public void Vertex_ToProtobufValue_SerializesUntypedObjectsRecursively()
    {
        var value = VertexAIChatClient.ToProtobufValue(new { ok = true, label = "x" });

        Assert.Equal(ProtobufValue.KindOneofCase.StructValue, value.KindCase);
        Assert.True(value.StructValue.Fields["ok"].BoolValue);
        Assert.Equal("x", value.StructValue.Fields["label"].StringValue);
    }

    private static AIFunction RichFunction() => new StaticSchemaFunction(
        "lookup_orders",
        "Look up orders for a customer.",
        JsonDocument.Parse(SchemaJson).RootElement);

    private static object? CanonicalDocument(Document document) => document.Type switch
    {
        DocumentType.Null => null,
        DocumentType.Bool => document.AsBool(),
        DocumentType.Double => CanonNumber(document.AsDouble()),
        DocumentType.Int => CanonNumber(document.AsInt()),
        DocumentType.Long => CanonNumber(document.AsLong()),
        DocumentType.String => document.AsString(),
        DocumentType.List => document.AsList().Select(CanonicalDocument).ToList(),
        DocumentType.Dictionary => document.AsDictionary()
            .ToDictionary(kv => kv.Key, kv => CanonicalDocument(kv.Value)),
        _ => null
    };

    private static object? CanonValue(ProtobufValue value) => value.KindCase switch
    {
        ProtobufValue.KindOneofCase.NullValue => null,
        ProtobufValue.KindOneofCase.NumberValue => CanonNumber(value.NumberValue),
        ProtobufValue.KindOneofCase.StringValue => value.StringValue,
        ProtobufValue.KindOneofCase.BoolValue => value.BoolValue,
        ProtobufValue.KindOneofCase.StructValue => value.StructValue.Fields.ToDictionary(
            kv => kv.Key,
            kv => CanonValue(kv.Value)),
        ProtobufValue.KindOneofCase.ListValue => value.ListValue.Values.Select(CanonValue).ToList(),
        _ => value.ToString()
    };

    private static decimal CanonNumber(long value) => value;
    private static decimal CanonNumber(int value) => value;
    private static decimal CanonNumber(double value) => Convert.ToDecimal(value);

    private static string CanonString(object? value) => value switch
    {
        null => "null",
        string s => JsonSerializer.Serialize(s),
        bool b => b ? "true" : "false",
        decimal m => m.ToString("G", CultureInfo.InvariantCulture),
        IDictionary<string, object?> dictionary => "{" + string.Join(
            ",",
            dictionary
                .OrderBy(kv => kv.Key, StringComparer.Ordinal)
                .Select(kv => $"{JsonSerializer.Serialize(kv.Key)}:{CanonString(kv.Value)}")) + "}",
        IEnumerable<object?> list => "[" + string.Join(",", list.Select(CanonString)) + "]",
        _ => JsonSerializer.Serialize(value)
    };

    private sealed class StaticSchemaFunction : AIFunction
    {
        private readonly JsonElement _schema;

        public StaticSchemaFunction(string name, string description, JsonElement schema)
        {
            Name = name;
            Description = description;
            _schema = schema;
        }

        public override string Name { get; }

        public override string Description { get; }

        public override JsonElement JsonSchema => _schema;

        protected override ValueTask<object?> InvokeCoreAsync(
            AIFunctionArguments arguments,
            CancellationToken cancellationToken) =>
            ValueTask.FromResult<object?>("ok");
    }
}
