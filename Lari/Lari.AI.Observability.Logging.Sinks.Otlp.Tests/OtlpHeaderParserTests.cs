using Xunit;

namespace Lari.AI.Observability.Logging.Sinks.Otlp.Tests;

public class OtlpHeaderParserTests
{
    private static Func<string, string?> Env(params (string Name, string Value)[] values)
    {
        var map = values.ToDictionary(v => v.Name, v => v.Value);
        return name => map.GetValueOrDefault(name);
    }

    [Fact]
    public void Read_NothingSet_IsEmpty() => Assert.Empty(OtlpHeaderParser.Read(Env()));

    [Fact]
    public void Read_SharedVariable_IsUsed()
    {
        var headers = OtlpHeaderParser.Read(Env((OtlpHeaderParser.SharedVariable, "authorization=Bearer abc, x-tenant=t1")));

        Assert.Equal("Bearer abc", headers["authorization"]);
        Assert.Equal("t1", headers["x-tenant"]);
    }

    [Fact]
    public void Read_LogsVariableWinsEntirely_NoMerge()
    {
        var headers = OtlpHeaderParser.Read(Env(
            (OtlpHeaderParser.SharedVariable, "authorization=shared,x-extra=1"),
            (OtlpHeaderParser.LogsVariable, "authorization=logs")));

        Assert.Single(headers);
        Assert.Equal("logs", headers["authorization"]);
    }

    [Fact]
    public void Read_BlankLogsVariable_FallsBackToShared()
    {
        var headers = OtlpHeaderParser.Read(Env(
            (OtlpHeaderParser.SharedVariable, "a=1"),
            (OtlpHeaderParser.LogsVariable, "  ")));

        Assert.Equal("1", headers["a"]);
    }

    [Fact]
    public void Parse_UrlDecodesValues_AndKeepsEqualsSignsInTheValue()
    {
        var headers = OtlpHeaderParser.Parse("authorization=Basic%20dXNlcjpwYXNz%3D%3D, x-note=a%2Cb=c");

        Assert.Equal("Basic dXNlcjpwYXNz==", headers["authorization"]);
        Assert.Equal("a,b=c", headers["x-note"]);
    }

    [Fact]
    public void Parse_TrimsKeys_AndLaterDuplicateReplacesEarlier()
    {
        var headers = OtlpHeaderParser.Parse("  X-Key  =one,x-key=two");

        Assert.Single(headers);
        Assert.Equal("two", headers["X-KEY"]);
    }

    [Theory]
    [InlineData("novalue")]
    [InlineData("=value")]
    [InlineData("bad name=1")]
    [InlineData("bad/name=1")]
    [InlineData("na:me=1")]
    public void Parse_BadEntry_Throws(string text) => Assert.Throws<FormatException>(() => OtlpHeaderParser.Parse(text));

    [Fact]
    public void Parse_InvalidPercentEscape_StaysLiteral() =>
        Assert.Equal("100%zz%", OtlpHeaderParser.Parse("a=100%zz%")["a"]);

    [Fact]
    public void Parse_ControlCharacterInValue_Throws() =>
        Assert.Throws<FormatException>(() => OtlpHeaderParser.Parse("a=x%0D%0Ainjected: 1"));

    [Fact]
    public void Parse_TwentyEntries_AreAccepted_TwentyOneThrow()
    {
        string List(int n) => string.Join(",", Enumerable.Range(1, n).Select(i => $"h{i}=v"));

        Assert.Equal(OtlpHeaderParser.MaxEntries, OtlpHeaderParser.Parse(List(OtlpHeaderParser.MaxEntries)).Count);
        Assert.Throws<FormatException>(() => OtlpHeaderParser.Parse(List(OtlpHeaderParser.MaxEntries + 1)));
    }

    [Fact]
    public void Parse_TooLongValue_Throws() =>
        Assert.Throws<FormatException>(() => OtlpHeaderParser.Parse("a=" + new string('x', OtlpHeaderParser.MaxValueLength + 1)));

    [Fact]
    public void Parse_ErrorMessagesNameTheVariableAndNeverTheValue()
    {
        var ex = Assert.Throws<FormatException>(() => OtlpHeaderParser.Parse("ok=1,bad name=topsecret", OtlpHeaderParser.LogsVariable));

        Assert.Contains(OtlpHeaderParser.LogsVariable, ex.Message, StringComparison.Ordinal);
        Assert.Contains("entry 2", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("topsecret", ex.Message, StringComparison.Ordinal);
    }
}
