using Lari.AI.Core.Integrations.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.Integrations.ManagedApi;
using Lari.AI.Runtime.Tools.Infrastructure.InMemory;
using Lari.AI.Runtime.Tools.Reflection;
using System.ComponentModel;
using System.Text.Json;
using Xunit;

namespace Lari.AI.Runtime.Tests.Tools.Reflection;

public sealed class ToolSchemaGeneratorTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public enum Mode
    {
        Fast,
        Full
    }

    public sealed record Filter(string Field, int Max);

    private sealed class SampleTool
    {
        [LariTool("sample")]
        [Description("Sample tool.")]
        public string Sample(
            int? limit,
            Mode mode,
            string[] tags,
            Filter filter,
            short page = 1)
            => "ok";
    }

    private static async Task<JsonElement> SchemaOfAsync(object tool, string name)
    {
        var registry = new InMemoryToolRegistry();
        await registry.RegisterAsync(tool.GetType(), tool, cancellationToken: Ct);
        var descriptor = (await registry.GetDescriptorAsync(name, Ct))!;
        return new DescriptorAIFunction(descriptor).JsonSchema;
    }

    [Fact]
    public async Task ReflectionTool_SchemaKeepsNullableEnumArrayObjectAndNumericDetail()
    {
        var schema = await SchemaOfAsync(new SampleTool(), "sample");
        var properties = schema.GetProperty("properties");

        var limitType = properties.GetProperty("limit").GetProperty("type");
        Assert.Equal(JsonValueKind.Array, limitType.ValueKind);
        Assert.Equal(["integer", "null"], limitType.EnumerateArray().Select(e => e.GetString()).ToArray());

        var mode = properties.GetProperty("mode");
        Assert.Equal(["Fast", "Full"], mode.GetProperty("enum").EnumerateArray().Select(e => e.GetString()).ToArray());

        Assert.Equal("string", properties.GetProperty("tags").GetProperty("items").GetProperty("type").GetString());

        var filter = properties.GetProperty("filter");
        Assert.Equal("object", filter.GetProperty("type").GetString());
        Assert.True(filter.GetProperty("properties").TryGetProperty("Field", out _));
        Assert.True(filter.GetProperty("properties").TryGetProperty("Max", out _));

        var page = properties.GetProperty("page");
        Assert.Equal("integer", page.GetProperty("type").GetString());
        Assert.Equal(1, page.GetProperty("default").GetInt32());

        Assert.Equal(
            ["limit", "mode", "tags", "filter"],
            schema.GetProperty("required").EnumerateArray().Select(e => e.GetString()).ToArray());
        Assert.False(schema.GetProperty("additionalProperties").GetBoolean());
    }

    private sealed class SnapshotTool
    {
        [LariTool("snap_int")] public string IntValue(int value) => "";
        [LariTool("snap_short_default")] public string ShortDefault(short page = 1) => "";
        [LariTool("snap_nullable")] public string Nullable(int? limit) => "";
        [LariTool("snap_enum")] public string Enum(Mode mode) => "";
        [LariTool("snap_array")] public string Array(string[] tags) => "";
        [LariTool("snap_record")] public string Record(Filter filter) => "";
        [LariTool("snap_guid")] public string GuidValue(Guid id) => "";
        [LariTool("snap_date")] public string Date(DateTimeOffset at) => "";
        [LariTool("snap_bool")] public string Bool(bool flag) => "";
        [LariTool("snap_double")] public string Double(double ratio) => "";
        [LariTool("snap_list")] public string List(List<int> numbers) => "";
        [LariTool("snap_dictionary")] public string Dictionary(Dictionary<string, string> map) => "";
        [LariTool("snap_described")] public string Described([Description("The thing.")] string thing) => "";
    }

    [Theory]
    [InlineData("snap_int", """{"type":"object","properties":{"value":{"type":"integer"}},"required":["value"],"additionalProperties":false}""")]
    [InlineData("snap_short_default", """{"type":"object","properties":{"page":{"type":"integer","default":1}},"additionalProperties":false}""")]
    [InlineData("snap_nullable", """{"type":"object","properties":{"limit":{"type":["integer","null"]}},"required":["limit"],"additionalProperties":false}""")]
    [InlineData("snap_enum", """{"type":"object","properties":{"mode":{"enum":["Fast","Full"],"type":"string"}},"required":["mode"],"additionalProperties":false}""")]
    [InlineData("snap_array", """{"type":"object","properties":{"tags":{"type":"array","items":{"type":"string"}}},"required":["tags"],"additionalProperties":false}""")]
    [InlineData("snap_record", """{"type":"object","properties":{"filter":{"type":"object","properties":{"Field":{"type":"string"},"Max":{"type":"integer"}},"required":["Field","Max"]}},"required":["filter"],"additionalProperties":false}""")]
    [InlineData("snap_guid", """{"type":"object","properties":{"id":{"type":"string","format":"uuid"}},"required":["id"],"additionalProperties":false}""")]
    [InlineData("snap_date", """{"type":"object","properties":{"at":{"type":"string","format":"date-time"}},"required":["at"],"additionalProperties":false}""")]
    [InlineData("snap_bool", """{"type":"object","properties":{"flag":{"type":"boolean"}},"required":["flag"],"additionalProperties":false}""")]
    [InlineData("snap_double", """{"type":"object","properties":{"ratio":{"type":"number"}},"required":["ratio"],"additionalProperties":false}""")]
    [InlineData("snap_list", """{"type":"object","properties":{"numbers":{"type":"array","items":{"type":"integer"}}},"required":["numbers"],"additionalProperties":false}""")]
    [InlineData("snap_dictionary", """{"type":"object","properties":{"map":{"type":"object","additionalProperties":{"type":"string"}}},"required":["map"],"additionalProperties":false}""")]
    [InlineData("snap_described", """{"type":"object","properties":{"thing":{"type":"string","description":"The thing."}},"required":["thing"],"additionalProperties":false}""")]
    public async Task GeneratedSchema_MatchesTheSnapshot(string toolName, string expected)
    {
        var registry = new InMemoryToolRegistry();
        var tool = new SnapshotTool();
        await registry.RegisterAsync(tool.GetType(), tool, cancellationToken: Ct);

        var descriptor = (await registry.GetDescriptorAsync(toolName, Ct))!;

        Assert.Equal(expected, descriptor.InputSchemaJson);
    }

    [Fact]
    public async Task EveryRegistryDescriptorHasASchema()
    {
        var reflection = new InMemoryToolRegistry();
        var sample = new SnapshotTool();
        await reflection.RegisterAsync(sample.GetType(), sample, cancellationToken: Ct);
        Assert.All(await reflection.ListAsync(ToolQuery.All, Ct), descriptor => Assert.NotNull(descriptor.InputSchemaJson));

        var api = ManagedToolRegistry.ToDescriptor(new ApiToolRecord(
            Guid.NewGuid(), "t", "api", "api_tool", "d", "GET", "https://api.example.test/x/{{id}}", null, "application/json",
            new Dictionary<string, string>(), [new ApiToolParameter("id", "The id.", "Int32", true)], true, ToolRisk.ReadOnly,
            false, [], [], 30, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));
        Assert.NotNull(api.InputSchemaJson);
        Assert.Equal(
            "integer",
            JsonDocument.Parse(api.InputSchemaJson!).RootElement.GetProperty("properties").GetProperty("id").GetProperty("type").GetString());

        var mcp = ManagedToolRegistry.ToDescriptor(
            new ManagedMcpTool("s", "mcp_tool", "d", """{"type":"object","properties":{}}""", [], true, ToolRisk.ReadOnly, false, [], []));
        Assert.NotNull(mcp.InputSchemaJson);
    }
}
