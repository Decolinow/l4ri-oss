using System.Text.Json;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Runtime.Tools.Reflection;
using Xunit;

namespace Lari.AI.Runtime.Tests.Tools.Reflection;

public sealed class ToolSchemaFromParametersTests
{
    [Fact]
    public void Build_EmitsItemsSchemaForArrayParameters()
    {
        var schemaJson = ToolSchemaFromParameters.Build(
        [
            new ToolParameterDescriptor("tags", "Labels to attach.", "string[]", true),
            new ToolParameterDescriptor("counts", "Per-scene counts.", "int[]", false),
            new ToolParameterDescriptor("rawList", "Untyped list.", "array", false)
        ]);

        using var doc = JsonDocument.Parse(schemaJson);
        var props = doc.RootElement.GetProperty("properties");

        Assert.Equal("array", props.GetProperty("tags").GetProperty("type").GetString());
        Assert.Equal("string", props.GetProperty("tags").GetProperty("items").GetProperty("type").GetString());

        Assert.Equal("array", props.GetProperty("counts").GetProperty("type").GetString());
        Assert.Equal("integer", props.GetProperty("counts").GetProperty("items").GetProperty("type").GetString());

        Assert.Equal("array", props.GetProperty("rawList").GetProperty("type").GetString());
        Assert.Equal("string", props.GetProperty("rawList").GetProperty("items").GetProperty("type").GetString());
    }
}
