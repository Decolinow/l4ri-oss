using Lari.AI.Core.Placeholders.Domain;
using Xunit;

namespace Lari.AI.Core.Tests.Placeholders.Domain;

public class PlaceholderValidationTests
{
    [Fact]
    public void EnsureValid_WhenNameIsMissing_Throws()
    {
        var definition = new PlaceholderDefinition { Name = "  ", Value = "x" };

        Assert.Throws<ArgumentException>(() => PlaceholderValidation.EnsureValid(definition));
    }

    [Theory]
    [InlineData("userId")]
    [InlineData("SessionId")]
    [InlineData("TENANTID")]
    [InlineData("runId")]
    [InlineData("agentId")]
    [InlineData("agentName")]
    [InlineData("approvalGranted")]
    [InlineData("APPROVALGRANTED")]
    [InlineData("utcNow")]
    [InlineData("date")]
    [InlineData("time")]
    public void EnsureValid_WhenNameIsReserved_ThrowsRegardlessOfCase(string reservedName)
    {
        var definition = new PlaceholderDefinition { Name = reservedName, Value = "x" };

        Assert.Throws<ArgumentException>(() => PlaceholderValidation.EnsureValid(definition));
    }

    [Fact]
    public void ReservedSystemNames_EqualTheSystemDefinitionNames()
    {
        var definitionNames = PlaceholderValidation.SystemDefinitions
            .Select(definition => definition.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        Assert.True(definitionNames.SetEquals(PlaceholderValidation.ReservedSystemNames));
        Assert.Equal(PlaceholderValidation.SystemDefinitions.Count, definitionNames.Count);
        Assert.Contains("approvalGranted", PlaceholderValidation.ReservedSystemNames);
        Assert.True(PlaceholderValidation.IsReserved("APPROVALGRANTED"));
    }

    [Fact]
    public void SystemDefinitions_DeclareApprovalGrantedWithDescriptionAndOwner()
    {
        var definition = Assert.Single(
            PlaceholderValidation.SystemDefinitions,
            item => item.Name == "approvalGranted");

        Assert.Equal("System runtime", definition.OwnerModule);
        Assert.False(string.IsNullOrWhiteSpace(definition.Description));
    }

    [Fact]
    public void EnsureValid_FixedSourceWithoutValue_Throws()
    {
        var definition = new PlaceholderDefinition { Name = "greeting", Source = PlaceholderSourceKind.Fixed, Value = null };

        Assert.Throws<ArgumentException>(() => PlaceholderValidation.EnsureValid(definition));
    }

    [Fact]
    public void EnsureValid_EnvironmentVariableSourceWithoutValue_Throws()
    {
        var definition = new PlaceholderDefinition
        {
            Name = "apiHost",
            Source = PlaceholderSourceKind.EnvironmentVariable,
            Value = null
        };

        Assert.Throws<ArgumentException>(() => PlaceholderValidation.EnsureValid(definition));
    }

    [Fact]
    public void EnsureValid_ToolResultSourceWithoutToolName_Throws()
    {
        var definition = new PlaceholderDefinition
        {
            Name = "weather",
            Source = PlaceholderSourceKind.ToolResult,
            ToolName = null
        };

        Assert.Throws<ArgumentException>(() => PlaceholderValidation.EnsureValid(definition));
    }

    [Theory]
    [MemberData(nameof(ValidDefinitions))]
    public void EnsureValid_ForWellFormedDefinitions_DoesNotThrow(PlaceholderDefinition definition)
    {
        var exception = Record.Exception(() => PlaceholderValidation.EnsureValid(definition));

        Assert.Null(exception);
    }

    public static TheoryData<PlaceholderDefinition> ValidDefinitions() => new()
    {
        new PlaceholderDefinition { Name = "greeting", Source = PlaceholderSourceKind.Fixed, Value = "hello" },
        new PlaceholderDefinition { Name = "apiHost", Source = PlaceholderSourceKind.EnvironmentVariable, Value = "API_HOST" },
        new PlaceholderDefinition { Name = "weather", Source = PlaceholderSourceKind.ToolResult, ToolName = "get_weather" }
    };
}
