using Lari.AI.Core.Tools.Domain;
using System.Text.Json;
using Xunit;

namespace Lari.AI.Core.Tests.Tools.Domain;

public class ToolDescriptorTests
{
    private const string Schema = """{"type":"object","properties":{"q":{"type":"string"}},"required":["q"]}""";

    [Fact]
    public void InputSchemaJson_DefaultsToNull()
    {
        var descriptor = new ToolDescriptor("t", "d", []);

        Assert.Null(descriptor.InputSchemaJson);
    }

    [Fact]
    public void WithSchema_KeepsParameters()
    {
        var descriptor = new ToolDescriptor("t", "d", [new ToolParameterDescriptor("q", "query", "String", true)]);

        var withSchema = descriptor with { InputSchemaJson = "{}" };

        Assert.Equal("{}", withSchema.InputSchemaJson);
        var parameter = Assert.Single(withSchema.Parameters);
        Assert.Equal("q", parameter.Name);
    }

    [Fact]
    public void RoundTripsThroughSystemTextJson()
    {
        var descriptor = new ToolDescriptor("t", "d", [new ToolParameterDescriptor("q", "query", "String", true)])
        {
            InputSchemaJson = Schema
        };

        var json = JsonSerializer.Serialize(descriptor);
        var back = JsonSerializer.Deserialize<ToolDescriptor>(json)!;

        Assert.Equal(Schema, back.InputSchemaJson);
        Assert.Equal("t", back.Name);
        Assert.Equal("q", Assert.Single(back.Parameters).Name);
    }

    [Fact]
    public void ADescriptorStoredBeforeTheSchemaExisted_StillLoads()
    {
        const string stored = """{"Name":"t","Description":"d","Parameters":[],"Risk":0,"RequiresApproval":false}""";

        var descriptor = JsonSerializer.Deserialize<ToolDescriptor>(stored)!;

        Assert.Null(descriptor.InputSchemaJson);
    }
}
