using System.Dynamic;
using System.Text.Json;
using Lari.AI.Providers.Anthropic.Chat;
using Xunit;

namespace Lari.AI.Providers.Anthropic.Tests;

/// <summary>A tool call is replayed from a database; its arguments must be sent as the first request sent them.</summary>
public sealed class AnthropicToolInputTests
{
    private static string Sent(IDictionary<string, object?>? arguments) => AnthropicToolInput.Canonical(arguments).ToJsonString();

    [Fact]
    public void KeysAreSortedAndNumbersWrittenOneWay_WhateverTheStoreDid()
    {
        var modelOutput = JsonSerializer.Deserialize<IDictionary<string, object?>>(
            "{\"min\":1,\"max\":9.50,\"n\":{\"z\":[2.0,\"a\",null,true],\"b\":0.10}}")!;
        // The same call as a MongoDB read returns it (CLR numbers, a document for the nested object).
        dynamic nested = new ExpandoObject();
        var nestedMap = (IDictionary<string, object?>)nested;
        nestedMap["b"] = 0.1;
        nestedMap["z"] = new List<object?> { 2.0, "a", null, true };
        var fromMongo = new Dictionary<string, object?> { ["max"] = 9.5, ["n"] = nested, ["min"] = 1 };
        // And as a PostgreSQL jsonb read returns it (keys sorted by length, numbers kept as written).
        var fromJsonb = JsonSerializer.Deserialize<IDictionary<string, object?>>(
            "{\"n\":{\"b\":0.10,\"z\":[2.0,\"a\",null,true]},\"max\":9.50,\"min\":1}")!;

        var first = Sent(modelOutput);
        Assert.Equal("{\"max\":9.5,\"min\":1,\"n\":{\"b\":0.1,\"z\":[2,\"a\",null,true]}}", first);
        Assert.Equal(first, Sent(fromMongo));
        Assert.Equal(first, Sent(fromJsonb));
        // MongoDB reads a double back with 17 digits.
        Assert.Equal(first, Sent(JsonSerializer.Deserialize<IDictionary<string, object?>>(
            "{\"max\":9.5,\"min\":1,\"n\":{\"b\":0.10000000000000001,\"z\":[2.0,\"a\",null,true]}}")!));
    }

    [Fact]
    public void NoArguments_AreAnEmptyObject()
    {
        Assert.Equal("{}", Sent(null));
        Assert.Equal("{}", Sent(new Dictionary<string, object?>()));
    }

    [Fact]
    public void StringsKeepTheirText()
    {
        var arguments = new Dictionary<string, object?> { ["q"] = "identifier \"x\" é \n tab\t" };
        Assert.Equal(JsonSerializer.Serialize(arguments), Sent(arguments));
    }
}
