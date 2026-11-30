using Lari.AI.Runtime.Tools.Pipeline;
using Xunit;

namespace Lari.AI.Runtime.Tests.Tools.Pipeline;

public sealed class ToolArgumentValidatorTests
{
    private const string FilterSchema = """
        {"type":"object","properties":{
          "limit":{"type":["integer","null"]},
          "mode":{"type":"string","enum":["Fast","Full"]},
          "tags":{"type":"array","items":{"type":"string"}},
          "filter":{"type":"object","properties":{"Field":{"type":"string"},"Max":{"type":"integer"}},"required":["Field","Max"]}
        },"required":["mode"],"additionalProperties":false}
        """;

    private static IReadOnlyList<string> Validate(string schema, string arguments)
        => ToolArgumentValidator.Validate(schema, arguments);

    [Fact]
    public void ValidArguments_ProduceNoMessages()
    {
        Assert.Empty(Validate(FilterSchema, """{"mode":"Fast","limit":3,"tags":["a"],"filter":{"Field":"f","Max":2}}"""));
    }

    [Fact]
    public void MissingRequired_IsReportedWithTheParameterNames()
    {
        var messages = Validate(FilterSchema, "{}");

        Assert.Equal(["missing required parameter(s) mode"], messages);
    }

    [Fact]
    public void WrongPrimitiveType_NamesThePathAndBothTypes()
    {
        var messages = Validate(FilterSchema, """{"mode":"Fast","limit":"three"}""");

        Assert.Equal(["limit: expected integer or null but received string"], messages);
    }

    [Fact]
    public void NullIsAcceptedWhereTheTypeAllowsIt()
    {
        Assert.Empty(Validate(FilterSchema, """{"mode":"Fast","limit":null}"""));
    }

    [Fact]
    public void EnumValueNotInTheList_IsReported()
    {
        var messages = Validate(FilterSchema, """{"mode":"Slow"}""");

        Assert.Equal(["mode: expected one of Fast, Full but received \"Slow\""], messages);
    }

    [Fact]
    public void EnumMatchingIgnoresCaseLikeTheInvokerDoes()
    {
        Assert.Empty(Validate(FilterSchema, """{"mode":"fast"}"""));
    }

    [Fact]
    public void ArrayItemOfTheWrongType_NamesTheIndex()
    {
        var messages = Validate(FilterSchema, """{"mode":"Fast","tags":["a",2]}""");

        Assert.Equal(["tags[1]: expected string but received number"], messages);
    }

    [Fact]
    public void NestedRequiredPropertyMissing_NamesTheNestedPath()
    {
        var messages = Validate(FilterSchema, """{"mode":"Fast","filter":{"Field":"f"}}""");

        Assert.Equal(["filter.Max: required property is missing"], messages);
    }

    [Fact]
    public void NestedWrongType_NamesTheNestedPath()
    {
        var messages = Validate(FilterSchema, """{"mode":"Fast","filter":{"Field":"f","Max":"x"}}""");

        Assert.Equal(["filter.Max: expected integer but received string"], messages);
    }

    [Fact]
    public void ExtraProperty_IsRejectedWhenAdditionalPropertiesIsFalse()
    {
        var messages = Validate(FilterSchema, """{"mode":"Fast","extra":1}""");

        Assert.Equal(["extra: unexpected property"], messages);
    }

    [Fact]
    public void ExtraProperty_IsAllowedWhenTheKeywordIsAbsent()
    {
        const string schema = """{"type":"object","properties":{"a":{"type":"string"}}}""";

        Assert.Empty(Validate(schema, """{"a":"x","b":1}"""));
    }

    [Fact]
    public void PropertyNamesMatchIgnoringCase()
    {
        Assert.Empty(Validate(FilterSchema, """{"MODE":"Fast","LIMIT":1}"""));
    }

    [Fact]
    public void UnknownKeywords_AreIgnoredNotRejected()
    {
        const string schema = """
            {"type":"object","properties":{
              "when":{"type":"string","format":"date-time","pattern":"^x"},
              "choice":{"oneOf":[{"type":"string"},{"type":"integer"}]},
              "ref":{"$ref":"#/definitions/x"}
            },"required":["when"]}
            """;

        Assert.Empty(Validate(schema, """{"when":"not a date","choice":true,"ref":1}"""));
    }

    [Theory]
    [InlineData("[1,2]")]
    [InlineData("\"text\"")]
    [InlineData("3")]
    public void ArgumentsThatAreNotAnObject_GiveOneMessage(string arguments)
    {
        var messages = Validate(FilterSchema, arguments);

        Assert.Equal(["arguments must be a JSON object"], messages);
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("null")]
    public void BlankOrNullArguments_AreAnEmptyObject(string arguments)
    {
        Assert.Equal(["missing required parameter(s) mode"], Validate(FilterSchema, arguments));
        Assert.Empty(Validate("""{"type":"object","properties":{}}""", arguments));
    }

    [Fact]
    public void MalformedArgumentsText_IsLeftToTheInvoker()
    {
        Assert.Empty(Validate(FilterSchema, "{not json"));
    }

    [Fact]
    public void ASchemaThatIsNotParseable_AcceptsEverything()
    {
        Assert.Empty(Validate("not a schema", """{"a":1}"""));
    }
}
