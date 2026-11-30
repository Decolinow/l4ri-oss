using Lari.AI.VectorStorage.Qdrant.Storage;
using Qdrant.Client.Grpc;
using Xunit;

namespace Lari.AI.VectorStorage.Qdrant.Tests;

/// <summary>A filter condition is typed like the payload value written for the same .NET type, so it can match what was stored.</summary>
public sealed class QdrantFilterTypingTests
{
    private static Condition Single(object? value)
    {
        var filter = QdrantVectorStore.BuildFilter(new Dictionary<string, object> { ["field"] = value! });
        Assert.NotNull(filter);
        return Assert.Single(filter.Must);
    }

    [Theory]
    [InlineData(1.5f)]
    [InlineData(2.25d)]
    public void AFloatingPointCondition_IsARangeOnThePayloadDouble(object value)
    {
        var expected = Convert.ToDouble(value);

        var range = Single(value).Field.Range;

        Assert.Equal(expected, range.Gte);
        Assert.Equal(expected, range.Lte);
        Assert.Equal(expected, value.ToPayloadValue().DoubleValue);
    }

    [Theory]
    [InlineData((short)7)]
    [InlineData((byte)7)]
    [InlineData(7)]
    [InlineData(7L)]
    public void AnIntegerCondition_MatchesAnIntegerPayload(object value)
    {
        Assert.Equal(7L, Single(value).Field.Match.Integer);
        Assert.Equal(Value.KindOneofCase.IntegerValue, value.ToPayloadValue().KindCase);
    }

    [Fact]
    public void ABooleanCondition_MatchesABooleanPayload()
    {
        Assert.True(Single(true).Field.Match.Boolean);
        Assert.Equal(Value.KindOneofCase.BoolValue, true.ToPayloadValue().KindCase);
    }

    [Fact]
    public void AStringCondition_IsAKeywordMatch()
        => Assert.Equal("abc", Single("abc").Field.Match.Keyword);

    [Fact]
    public void ANullCondition_DoesNotThrow_AndMatchesAMissingField()
        => Assert.Equal("field", Single(null).IsEmpty.Key);
}
