using System.Text.Json;
using Lari.AI.Core.Providers.Domain;
using Xunit;

namespace Lari.AI.Core.Tests.Providers;

public sealed class ProviderSafeSchemaTests
{
    private static JsonElement Parse(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private static JsonElement Anthropic(string json) => ProviderSafeSchema.Sanitize(Parse(json), ProviderSchemaDialect.Anthropic);

    [Fact]
    public void AnthropicLosesNumericStringAndLargeArrayBoundsAtEveryDepth()
    {
        var result = Anthropic("""
            {"type":"object","properties":{
              "n":{"type":"number","minimum":0,"maximum":1,"multipleOf":0.1,"exclusiveMinimum":0},
              "s":{"type":"string","minLength":1,"maxLength":5,"description":"keep"},
              "a":{"type":"array","minItems":2,"maxItems":4,"items":{"type":"object","properties":{"k":{"type":"integer","minimum":3}}}}},
             "$defs":{"d":{"type":"string","maxLength":3}}}
            """);

        var text = result.GetRawText();
        foreach (var keyword in new[] { "minimum", "maximum", "multipleOf", "exclusiveMinimum", "minLength", "maxLength", "minItems", "maxItems" })
        {
            Assert.DoesNotContain($"\"{keyword}\"", text, StringComparison.Ordinal);
        }

        Assert.Equal("keep", result.GetProperty("properties").GetProperty("s").GetProperty("description").GetString());
    }

    [Fact]
    public void AnthropicKeepsMinItemsOfZeroOrOneAndAdditionalPropertiesFalse()
    {
        var result = Anthropic("""{"type":"object","additionalProperties":false,"properties":{"a":{"type":"array","minItems":1,"items":{"type":"string"}},"b":{"type":"array","minItems":0,"items":{"type":"string"}}}}""");

        Assert.False(result.GetProperty("additionalProperties").GetBoolean());
        Assert.Equal(1, result.GetProperty("properties").GetProperty("a").GetProperty("minItems").GetInt32());
        Assert.Equal(0, result.GetProperty("properties").GetProperty("b").GetProperty("minItems").GetInt32());
    }

    [Fact]
    public void AnthropicDropsOpenAdditionalPropertiesAndNotAndRewritesOneOfToAnyOf()
    {
        var result = Anthropic("""{"type":"object","additionalProperties":true,"properties":{"x":{"oneOf":[{"type":"string","maxLength":2},{"type":"integer"}],"not":{"type":"null"}}}}""");

        Assert.False(result.TryGetProperty("additionalProperties", out _));
        var x = result.GetProperty("properties").GetProperty("x");
        Assert.False(x.TryGetProperty("not", out _));
        Assert.False(x.TryGetProperty("oneOf", out _));
        Assert.Equal(2, x.GetProperty("anyOf").GetArrayLength());
        Assert.False(x.GetProperty("anyOf")[0].TryGetProperty("maxLength", out _));
    }

    [Fact]
    public void AnthropicRewritesNullableAsANullBranch()
    {
        var result = Anthropic("""{"type":"object","properties":{"a":{"type":"string","nullable":true},"b":{"type":"string","nullable":false},"nullable":{"type":"boolean"}}}""");

        var properties = result.GetProperty("properties");
        Assert.Equal("null", properties.GetProperty("a").GetProperty("anyOf")[1].GetProperty("type").GetString());
        Assert.Equal("string", properties.GetProperty("a").GetProperty("anyOf")[0].GetProperty("type").GetString());
        Assert.False(properties.GetProperty("b").TryGetProperty("nullable", out _));
        Assert.True(properties.TryGetProperty("nullable", out _));
    }

    [Fact]
    public void APropertyNamedLikeAKeywordIsKept()
    {
        var result = Anthropic("""{"type":"object","properties":{"minimum":{"type":"integer"},"maxLength":{"type":"string"}},"required":["minimum"]}""");

        Assert.True(result.GetProperty("properties").TryGetProperty("minimum", out _));
        Assert.True(result.GetProperty("properties").TryGetProperty("maxLength", out _));
    }

    [Fact]
    public void GeminiDropsOnlyTheStringBounds()
    {
        var result = ProviderSafeSchema.Sanitize(
            Parse("""{"type":"object","properties":{"s":{"type":"string","minLength":1,"maxLength":3},"n":{"type":"integer","minimum":1},"a":{"type":"array","maxItems":2,"items":{"type":"string"}}},"additionalProperties":true}"""),
            ProviderSchemaDialect.Gemini);

        var props = result.GetProperty("properties");
        Assert.False(props.GetProperty("s").TryGetProperty("minLength", out _));
        Assert.False(props.GetProperty("s").TryGetProperty("maxLength", out _));
        Assert.Equal(1, props.GetProperty("n").GetProperty("minimum").GetInt32());
        Assert.Equal(2, props.GetProperty("a").GetProperty("maxItems").GetInt32());
        Assert.True(result.GetProperty("additionalProperties").GetBoolean());
    }

    [Fact]
    public void TheInputIsNotModified()
    {
        var input = Parse("""{"type":"string","maxLength":3}""");

        _ = ProviderSafeSchema.Sanitize(input, ProviderSchemaDialect.Anthropic);

        Assert.Equal(3, input.GetProperty("maxLength").GetInt32());
    }
}
